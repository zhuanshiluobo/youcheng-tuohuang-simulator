using System;
using System.Collections.Generic;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Persistence;
using YC.AI.Policies;
using YC.Application.Sessions;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;

namespace YC.AI.Coordination
{
    public sealed class BotSeatConfiguration
    {
        public int PlayerId;
        public BotDifficultyId Difficulty = BotDifficultyId.Hard;
        public BotRelationStyleId Style = BotRelationStyleId.Balanced;
        public bool UseHardPreset;
        public BotHardModelPresetId HardPreset = BotHardModelPresetId.Balanced;
        public BotRouteStrategyId RouteStrategy = BotRouteStrategyId.Auto;
        public int BotRngSeed;
        public string DisplayName = string.Empty;
        public Dictionary<string, double> EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal);
    }

    /// <summary>
    /// P7 联机与恢复控制器：
    /// - 唯一控制权：仅 LaunchMode.Local 与 LaunchMode.Host 驱动 Bot；LaunchMode.Client 绝不运行 Bot。
    /// - 私密性：BotStateJson 与 InteractionLedger 仅保存在本地/房主端存档中，绝不进入公网状态广播。
    /// - 恢复一致性：恢复后按 GameId + ObserverPlayerId + SettledUpdateId 继续增量记账，不重复提交或重估历史。
    /// </summary>
    public sealed class BotMatchController
    {
        private readonly Dictionary<int, BotSeatConfiguration> configs = new Dictionary<int, BotSeatConfiguration>();

        public LaunchMode LaunchMode { get; }
        public BotSeatCoordinator Coordinator { get; }

        public BotMatchController(
            LaunchMode launchMode,
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions = null,
            IGameplayTextCatalog textCatalog = null,
            YC.Domain.Effects.EffectRegistry effectRegistry = null)
        {
            LaunchMode = launchMode;
            Coordinator = new BotSeatCoordinator(mapQuery, publicDefinitions, textCatalog, effectRegistry);
        }

        public static bool CanDriveBots(LaunchMode mode)
        {
            return mode == LaunchMode.Local || mode == LaunchMode.Host;
        }

        public void ConfigureBotSeat(
            BotSeatConfiguration config,
            IMapQueryService mapQuery,
            string gameId = "",
            IBotPolicy customPolicy = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (!CanDriveBots(LaunchMode))
            {
                throw new InvalidOperationException("联机客户端禁止运行 Bot 控制权，必须由房主唯一驱动。");
            }
            configs[config.PlayerId] = config;
            var policy = customPolicy ?? (config.Difficulty == BotDifficultyId.Hard && config.UseHardPreset
                ? BotDifficultyCatalog.CreateHardPresetPolicy(
                    config.HardPreset,
                    config.RouteStrategy,
                    mapQuery,
                    config.EffectValueOverrides)
                : BotDifficultyCatalog.CreatePolicy(
                    config.Difficulty,
                    config.Style,
                    config.RouteStrategy,
                    mapQuery,
                    config.EffectValueOverrides));
            Coordinator.RegisterBotSeat(config.PlayerId, policy, config.BotRngSeed, gameId);
        }

        public bool TryGetSeatConfiguration(int playerId, out BotSeatConfiguration config)
        {
            return configs.TryGetValue(playerId, out config);
        }

        /// <summary>
        /// 按 3:1 或 4:0 的推荐比例（主动进红区 vs 蹲坑）批量配置整桌人机席位，供 Unity 对局入口一键调用。
        /// </summary>
        public void ConfigureBotSeatsWithRouteMix(
            IReadOnlyList<BotSeatConfiguration> seatConfigs,
            IMapQueryService mapQuery,
            int matchSeed,
            string gameId = "")
        {
            if (seatConfigs == null || seatConfigs.Count == 0) return;
            var routes = BotDifficultyCatalog.AssignRoutesForBots(seatConfigs.Count, matchSeed);
            for (int i = 0; i < seatConfigs.Count; i++)
            {
                var cfg = seatConfigs[i];
                if (cfg == null) continue;
                cfg.RouteStrategy = routes[i];
                ConfigureBotSeat(cfg, mapQuery, gameId);
            }
        }

        public bool TryStep(GameSession session, int playerId, out BotDecision decision, out Execution.BotCommandSubmissionOutcome outcome)
        {
            decision = null;
            outcome = null;
            if (!CanDriveBots(LaunchMode)) return false;
            return Coordinator.TryStepSingleSeat(session, playerId, out decision, out outcome);
        }

        public string ExportBotStateJson(string gameId)
        {
            if (!CanDriveBots(LaunchMode)) return null;
            return BotPersistenceState.Serialize(
                gameId,
                Coordinator,
                pid => configs.TryGetValue(pid, out var cfg)
                    ? (cfg.Difficulty.ToString().ToLowerInvariant(),
                       cfg.Difficulty == BotDifficultyId.Hard && cfg.UseHardPreset
                           ? BotDifficultyCatalog.RoomStyleFromHardPreset(cfg.HardPreset)
                           : cfg.Style.ToString().ToLowerInvariant(),
                       cfg.BotRngSeed)
                    : ("hard", "balanced", pid * 1009),
                pid => configs.TryGetValue(pid, out var cfg) ? cfg : null);
        }

        public bool RestoreFromBotStateJson(
            string botStateJson,
            IMapQueryService mapQuery,
            int? restoredStateRevision = null,
            int? maxEventSequence = null)
        {
            if (!CanDriveBots(LaunchMode)) return false;
            var dto = BotPersistenceState.Deserialize(botStateJson);
            if (dto?.Seats == null) return false;

            foreach (var snap in dto.Seats)
            {
                if (snap == null) continue;
                var diff = ParseDifficulty(snap.DifficultyId);
                var hardPreset = BotHardModelPresetId.Balanced;
                bool useHardPreset = diff == BotDifficultyId.Hard &&
                    BotDifficultyCatalog.TryResolveHardPresetByProfileVersion(snap.ValueProfileVersion, out hardPreset);
                var style = useHardPreset ? BotRelationStyleId.Balanced : ParseStyle(snap.StyleId);
                var route = ParseRoute(snap.RouteStrategyId);
                ConfigureBotSeat(new BotSeatConfiguration
                {
                    PlayerId = snap.PlayerId,
                    Difficulty = diff,
                    Style = style,
                    UseHardPreset = useHardPreset,
                    HardPreset = hardPreset,
                    RouteStrategy = route,
                    BotRngSeed = snap.BotRngSeed,
                    DisplayName = snap.DisplayName ?? string.Empty,
                    EffectValueOverrides = snap.EffectValueOverrides != null
                        ? new Dictionary<string, double>(snap.EffectValueOverrides, StringComparer.Ordinal)
                        : new Dictionary<string, double>(StringComparer.Ordinal)
                }, mapQuery, dto.GameId);

                if (Coordinator.Seats.TryGetValue(snap.PlayerId, out var runtime))
                {
                    BotPersistenceState.RestoreSeatState(runtime, snap, restoredStateRevision, maxEventSequence);
                }
            }
            return true;
        }

        private static BotRouteStrategyId ParseRoute(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return BotRouteStrategyId.Auto;
            if (string.Equals(raw, "camp", StringComparison.OrdinalIgnoreCase)) return BotRouteStrategyId.Camp;
            if (string.Equals(raw, "redzone", StringComparison.OrdinalIgnoreCase)) return BotRouteStrategyId.RedZone;
            return BotRouteStrategyId.Auto;
        }

        private static BotDifficultyId ParseDifficulty(string raw)
        {
            if (Enum.TryParse<BotDifficultyId>(raw, true, out var d)) return d;
            return BotDifficultyId.Hard;
        }

        private static BotRelationStyleId ParseStyle(string raw)
        {
            if (Enum.TryParse<BotRelationStyleId>(raw, true, out var s)) return s;
            return BotRelationStyleId.Balanced;
        }
    }
}
