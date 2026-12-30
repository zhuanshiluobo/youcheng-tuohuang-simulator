using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace YC.Application.Sessions
{
    [Serializable]
    public sealed class BotSeatProfile
    {
        public string DifficultyId = BotSeatProfileCatalog.DefaultDifficultyId;
        public string RouteStyleId = BotSeatProfileCatalog.DefaultRouteStyleId;
        public string RelationStyleId = BotSeatProfileCatalog.DefaultRelationStyleId;
        public string DisplayName = string.Empty;
        public Dictionary<string, double> EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal);

        public BotSeatProfile Clone()
        {
            var copy = new BotSeatProfile
            {
                DifficultyId = DifficultyId ?? string.Empty,
                RouteStyleId = RouteStyleId ?? string.Empty,
                RelationStyleId = RelationStyleId ?? string.Empty,
                DisplayName = DisplayName ?? string.Empty,
                EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal)
            };

            if (EffectValueOverrides != null)
            {
                foreach (var pair in EffectValueOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key))
                    {
                        copy.EffectValueOverrides[pair.Key] = pair.Value;
                    }
                }
            }

            return copy;
        }
    }

    public sealed class BotOptionDescriptor
    {
        public BotOptionDescriptor(string id, string displayName, string description)
        {
            Id = id;
            DisplayName = displayName;
            Description = description;
        }

        public string Id { get; }
        public string DisplayName { get; }
        public string Description { get; }
    }

    public sealed class BotEffectValueDescriptor
    {
        public BotEffectValueDescriptor(
            string key,
            string displayName,
            double defaultValue,
            double minValue,
            double maxValue,
            string description)
        {
            Key = key;
            DisplayName = displayName;
            DefaultValue = defaultValue;
            MinValue = minValue;
            MaxValue = maxValue;
            Description = description;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public double DefaultValue { get; }
        public double MinValue { get; }
        public double MaxValue { get; }
        public string Description { get; }
    }

    /// <summary>
    /// 房间侧与存档侧共用的人机参数目录与校验器（不直接引用 YC.AI，保持分层隔离）。
    /// 后续新增难度档位只需在此目录与 AI 映射表中追加描述符，无需修改弹窗结构。
    /// </summary>
    public static class BotSeatProfileCatalog
    {
        public const string DefaultDifficultyId = "normal";
        public const string DefaultRouteStyleId = "auto";
        public const string DefaultRelationStyleId = "balanced";
        public const bool RouteStyleSelectable = false;
        public const bool RelationStyleSelectable = true;
        public const int MaxDisplayNameLength = 24;

        private static readonly BotOptionDescriptor[] DifficultyList =
        {
            new BotOptionDescriptor("easy", "简单", "保留较多容错与失误波动，适合新手练习"),
            new BotOptionDescriptor("normal", "标准", "采用最新多模式估值与动态规划，保留适度随机波动"),
            new BotOptionDescriptor("hard", "困难", "采用最新多模式全回合策略与企业样式协同，无随机波动，优先高收益连携与抢点")
        };

        private static readonly BotOptionDescriptor[] RouteStyleList =
        {
            new BotOptionDescriptor("auto", "自动搭配", "根据地图局势、规则模式与资源进度动态自主切换拓荒或基建策略"),
            new BotOptionDescriptor("redzone", "积极拓荒", "更倾向移城推进与探索高收益红色区域"),
            new BotOptionDescriptor("camp", "稳健基建", "更倾向经营基建、转化资源与稳健控区")
        };

        private static readonly BotOptionDescriptor[] RelationStyleList =
        {
            new BotOptionDescriptor("balanced", "均衡稳健", "本轮主干演化模型：攻防节奏、大板规划与终局收官均衡，适合作为困难默认对手"),
            new BotOptionDescriptor("vindictive", "强压对抗", "本轮名人堂压制模型：积极争夺关键航道、拆换影响力并反制领跑玩家"),
            new BotOptionDescriptor("neutral", "高分经营", "上轮长训经营模型：侧重自身企业升级、资源转化与城市建设拿分")
        };

        private static readonly BotEffectValueDescriptor[] AdvancedEffectList =
        {
            new BotEffectValueDescriptor("influence.place", "放置影响力", 10.0, 0.0, 100.0, "放置 1 枚影响力的基准参考估值"),
            new BotEffectValueDescriptor("influence.remove", "移除影响力", 9.0, 0.0, 100.0, "移除 1 枚影响力的基准参考估值"),
            new BotEffectValueDescriptor("influence.move", "调度影响力", 5.0, 0.0, 100.0, "调度 1 枚影响力的基准参考估值"),
            new BotEffectValueDescriptor("influence.replace", "替换影响力", 17.0, 0.0, 100.0, "整体替换 1 枚影响力的基准参考估值")
        };

        public static IReadOnlyList<BotOptionDescriptor> DifficultyOptions => DifficultyList;
        public static IReadOnlyList<BotOptionDescriptor> RouteStyleOptions => RouteStyleList;
        public static IReadOnlyList<BotOptionDescriptor> RelationStyleOptions => RelationStyleList;
        public static IReadOnlyList<BotEffectValueDescriptor> AdvancedEffectOptions => AdvancedEffectList;

        public static BotSeatProfile CreateDefault(int seatIndex = -1)
        {
            return new BotSeatProfile
            {
                DifficultyId = DefaultDifficultyId,
                RouteStyleId = DefaultRouteStyleId,
                RelationStyleId = DefaultRelationStyleId,
                DisplayName = BuildDefaultDisplayName(seatIndex),
                EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal)
            };
        }

        public static string BuildDefaultDisplayName(int seatIndex)
        {
            return seatIndex >= 0 ? $"人机 {seatIndex + 1}" : "人机";
        }

        public static bool TryNormalize(
            BotSeatProfile source,
            int seatIndex,
            out BotSeatProfile normalized,
            out string error)
        {
            var candidate = source == null ? CreateDefault(seatIndex) : source.Clone();
            candidate.DifficultyId = string.IsNullOrWhiteSpace(candidate.DifficultyId)
                ? DefaultDifficultyId
                : candidate.DifficultyId.Trim();
            candidate.RouteStyleId = string.IsNullOrWhiteSpace(candidate.RouteStyleId)
                ? DefaultRouteStyleId
                : candidate.RouteStyleId.Trim();
            candidate.RelationStyleId = string.IsNullOrWhiteSpace(candidate.RelationStyleId)
                ? DefaultRelationStyleId
                : candidate.RelationStyleId.Trim();
            candidate.DisplayName = string.IsNullOrWhiteSpace(candidate.DisplayName)
                ? BuildDefaultDisplayName(seatIndex)
                : candidate.DisplayName.Trim();

            if (candidate.DisplayName.Length > MaxDisplayNameLength)
            {
                candidate.DisplayName = candidate.DisplayName.Substring(0, MaxDisplayNameLength);
            }

            if (FindOption(DifficultyList, candidate.DifficultyId) == null)
            {
                normalized = null;
                error = $"未知人机难度档位: {candidate.DifficultyId}";
                return false;
            }

            if (FindOption(RouteStyleList, candidate.RouteStyleId) == null)
            {
                normalized = null;
                error = $"未知人机策略风格: {candidate.RouteStyleId}";
                return false;
            }

            if (FindOption(RelationStyleList, candidate.RelationStyleId) == null)
            {
                normalized = null;
                error = $"未知人机交互风格: {candidate.RelationStyleId}";
                return false;
            }

            if (!RouteStyleSelectable)
            {
                candidate.RouteStyleId = DefaultRouteStyleId;
            }

            if (!RelationStyleSelectable || !string.Equals(candidate.DifficultyId, "hard", StringComparison.Ordinal))
            {
                candidate.RelationStyleId = DefaultRelationStyleId;
            }

            var cleanedOverrides = new Dictionary<string, double>(StringComparer.Ordinal);
            if (candidate.EffectValueOverrides != null)
            {
                foreach (var pair in candidate.EffectValueOverrides)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key))
                    {
                        normalized = null;
                        error = "人机高级数值键不能为空。";
                        return false;
                    }

                    var descriptor = FindEffectDescriptor(pair.Key);
                    if (descriptor == null)
                    {
                        normalized = null;
                        error = $"未知人机高级效果键: {pair.Key}";
                        return false;
                    }

                    if (double.IsNaN(pair.Value) || double.IsInfinity(pair.Value) ||
                        pair.Value < descriptor.MinValue || pair.Value > descriptor.MaxValue)
                    {
                        normalized = null;
                        error = string.Format(
                            CultureInfo.InvariantCulture,
                            "人机高级数值 {0}={1} 超出允许范围 [{2}, {3}]。",
                            pair.Key,
                            pair.Value,
                            descriptor.MinValue,
                            descriptor.MaxValue);
                        return false;
                    }

                    var rounded = Math.Round(pair.Value, 2, MidpointRounding.AwayFromZero);
                    if (Math.Abs(rounded - descriptor.DefaultValue) > 0.005)
                    {
                        cleanedOverrides[descriptor.Key] = rounded;
                    }
                }
            }

            candidate.EffectValueOverrides = cleanedOverrides;
            normalized = candidate;
            error = string.Empty;
            return true;
        }

        public static bool TryValidate(BotSeatProfile profile, out string error)
        {
            if (profile == null)
            {
                error = "人机席位缺少 BotProfile 配置。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(profile.DifficultyId) || FindOption(DifficultyList, profile.DifficultyId) == null)
            {
                error = $"无效的人机难度档位: {profile.DifficultyId}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(profile.RouteStyleId) || FindOption(RouteStyleList, profile.RouteStyleId) == null)
            {
                error = $"无效的人机策略风格: {profile.RouteStyleId}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(profile.RelationStyleId) || FindOption(RelationStyleList, profile.RelationStyleId) == null)
            {
                error = $"无效的人机交互风格: {profile.RelationStyleId}";
                return false;
            }

            if (profile.EffectValueOverrides != null)
            {
                foreach (var pair in profile.EffectValueOverrides)
                {
                    var descriptor = FindEffectDescriptor(pair.Key);
                    if (descriptor == null)
                    {
                        error = $"无效的人机高级效果键: {pair.Key}";
                        return false;
                    }

                    if (double.IsNaN(pair.Value) || double.IsInfinity(pair.Value) ||
                        pair.Value < descriptor.MinValue || pair.Value > descriptor.MaxValue)
                    {
                        error = $"人机高级数值 {pair.Key} 超出范围。";
                        return false;
                    }
                }
            }

            error = string.Empty;
            return true;
        }

        public static string GetDifficultyName(string difficultyId)
        {
            return FindOption(DifficultyList, difficultyId)?.DisplayName ?? difficultyId ?? "未知";
        }

        public static string GetRouteStyleName(string routeStyleId)
        {
            return FindOption(RouteStyleList, routeStyleId)?.DisplayName ?? routeStyleId ?? "未知";
        }

        public static string GetRelationStyleName(string relationStyleId)
        {
            return FindOption(RelationStyleList, relationStyleId)?.DisplayName ?? relationStyleId ?? "未知";
        }

        public static BotEffectValueDescriptor FindEffectDescriptor(string effectKey)
        {
            if (string.IsNullOrWhiteSpace(effectKey))
            {
                return null;
            }

            return AdvancedEffectList.FirstOrDefault(item => string.Equals(item.Key, effectKey, StringComparison.Ordinal));
        }

        public static string FormatSummary(BotSeatProfile profile)
        {
            if (profile == null)
            {
                return RouteStyleSelectable ? "标准 · 自动搭配" : "人机｜标准";
            }

            var diff = GetDifficultyName(profile.DifficultyId);
            var customCount = profile.EffectValueOverrides == null ? 0 : profile.EffectValueOverrides.Count;
            var parts = new List<string> { diff };
            if (RouteStyleSelectable) parts.Add(GetRouteStyleName(profile.RouteStyleId));
            if (RelationStyleSelectable && string.Equals(profile.DifficultyId, "hard", StringComparison.Ordinal))
            {
                parts.Add(GetRelationStyleName(profile.RelationStyleId));
            }
            if (customCount > 0) parts.Add($"自定义{customCount}项");
            return "人机｜" + string.Join("·", parts);
        }

        private static BotOptionDescriptor FindOption(IEnumerable<BotOptionDescriptor> list, string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return list.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal));
        }
    }
}
