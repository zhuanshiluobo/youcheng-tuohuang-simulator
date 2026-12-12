using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace YC.Domain.Presentation
{
    /// <summary>统一错误码与异常脱敏目录：将 Domain、联机、房间、存档及 SDK 技术诊断码转为面向玩家的中文提示。</summary>
    public static class LocalizedErrorCatalog
    {
        private static readonly Dictionary<string, string> RoomReasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "not_room_host", "只有房主可以执行此操作。" },
            { "configuration_stale", "房间配置已变化，请按最新配置重试。" },
            { "unsupported_player_count", "当前实际人数不满足开局条件。" },
            { "map_requires_four_player", "四名玩家必须使用四人地图。" },
            { "missing_enterprise_dependency", "启用感染者需要同时启用企业。" },
            { "missing_entrepreneur_dependency", "启用企业家模式需要同时启用企业与感染者。" },
            { "entrepreneur_bots_unsupported", "企业家模式不支持人机。" },
            { "rule_mode_not_implemented", "所选规则模式尚未实现。" },
            { "content_not_ready", "所选内容组合或人数配方尚未完成。" },
            { "content_version_mismatch", "玩家的内容或规则版本与房间不一致。" },
            { "player_not_ready", "等待成员连接、身份验证及当前配置准备。" },
            { "seat_occupied", "目标座位已占用或已关闭。" },
            { "seat_swap_stale", "换座请求已失效，请重新申请。" },
            { "service_unavailable", "该服务暂不可用。" },
            { "room_protocol_mismatch", "房间协议不匹配，请使用相同版本。" },
            { "legacy_entity_state_unsupported", "旧对局状态无法可靠恢复。" },
            { "room is full.", "房间人数已满。" },
            { "room is full", "房间人数已满。" },
            { "room_full", "房间人数已满。" },
            { "room_not_found", "未找到对应房间，请核对房间号。" },
            { "already_in_room", "你当前已在房间中。" },
        };

        private static readonly Dictionary<string, string> DomainAndTechnicalCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // 影响力错误码
            { "invalidplayer", "目标玩家无效。" },
            { "influencenotfound", "未找到可操作的影响力。" },
            { "influenceownermismatch", "该影响力不属于当前目标玩家。" },
            { "insufficientsupply", "玩家供应区剩余标记不足。" },
            { "resourcetokenrequired", "该地块尚未开放或未放置资源点指示物。" },
            { "occupiedslot", "目标影响力槽位已被占用。" },
            { "opponentcitypresent", "目标地块存在其他玩家的移动城市。" },
            { "routecoveredbyroad", "目标航道无法放置影响力。" },

            // 规则与准备流程码
            { "preparation_framework_missing", "对局准备流程未正确初始化，请重新开局。" },
            { "simulation_transport_configuration_invalid", "联机同步通道配置异常，请返回房间重新连接。" },
            { "local_save_identity_invalid", "存档身份校验未通过，无法直接加载该存档。" },
            { "save_archive_corrupted", "存档文件已损坏或格式不兼容。" },
            { "content_pack_mismatch", "内容包版本或哈希不匹配，请确认扩展与 DIY 版本一致。" },
            { "presentation_manifest_invalid", "内容包表现清单格式无效，请检查 pack.json。" },
            { "presentation_icons_schema_invalid", "内容包图标配置 schemaVersion 无效（须为 1）。" },
            { "presentation_defaults_schema_invalid", "内容包默认表现配置 schemaVersion 无效（须为 1）。" },

            // 能力与动作原因码
            { "wrong_phase", "当前阶段不能发动。" },
            { "not_current_player", "尚未轮到本人行动。" },
            { "pending_choice_required", "请先完成当前选择。" },
            { "action_window_busy", "请先完成当前选择。" },
            { "insufficient_resources", "资源不足。" },
            { "insufficient_resource", "资源不足。" },
            { "insufficient_items", "所需标记或物品不足。" },
            { "insufficient_card_markers", "牌上可支付标记不足。" },
            { "action_group_occupied", "该行动正在执行或本次额度已用。" },
            { "usage_track_unavailable", "使用轨道尚未接通。" },
            { "usage_track_not_initialized", "使用轨道尚未初始化。" },
            { "usage_marker_departed", "使用轨道上的标记已离开。" },
            { "usage_track_version_mismatch", "使用轨道版本或声明不一致。" },
            { "usage_track_definition_mismatch", "使用轨道版本或声明不一致。" },
            { "usage_owner_changed", "该使用轨道不属于当前使用玩家。" },
            { "usage_track_host_managed", "使用标记只能由正式行动流程移动。" },
            { "style_action_used_this_round", "本回合已发动该行动。" },
            { "style_track_exhausted", "使用次数已耗尽。" },
            { "character_action_round_conflict", "本行动轮角色与该行动互斥。" },
            { "character_action_round_locked", "本行动轮角色与该行动互斥。" },
            { "character_instance_blocked", "本行动轮不能使用刚盖放的该角色。" },
            { "character_use_in_progress", "请先完成本次角色使用。" },
            { "character_window_closed", "该角色当前没有使用窗口。" },
            { "entry_cost_preview_unsupported", "入口费用预览尚未接通。" },
            { "action_fault_paused", "当前结算因异常暂停，请重试或返回房间。" },
            { "entry_payment_declined", "入口费用未支付，本次行动结束。" },
        };

        private static readonly Regex PureCodeLikeRegex = new Regex(@"^[A-Za-z0-9_.\-:]+$", RegexOptions.Compiled);
        private static readonly Regex CjkCharRegex = new Regex(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
        private static readonly Regex SdkEnumLeakRegex = new Regex(
            @"\b(?:k_EResult|k_EChatRoomEnterResponse|EResult\.|EChatRoomEnterResponse\.|EOS_|Result\.[A-Za-z]+|NetworkRuntimeRoot|Prefab)\b",
            RegexOptions.Compiled);

        public static string ResolveRoomReason(string codeOrMessage)
        {
            if (string.IsNullOrWhiteSpace(codeOrMessage))
            {
                return string.Empty;
            }

            var trimmed = codeOrMessage.Trim();
            if (RoomReasons.TryGetValue(trimmed, out var mapped))
            {
                return mapped;
            }

            if (DomainAndTechnicalCodes.TryGetValue(trimmed, out var domainMapped))
            {
                return domainMapped;
            }

            return SanitizePlayerMessage(trimmed, "房间操作未能完成，请重试。");
        }

        public static string ResolveInfluenceFailure(string failureCode)
        {
            if (string.IsNullOrWhiteSpace(failureCode))
            {
                return "影响力操作未能完成。";
            }

            var trimmed = failureCode.Trim();
            if (DomainAndTechnicalCodes.TryGetValue(trimmed, out var mapped))
            {
                return mapped;
            }

            return SanitizePlayerMessage(trimmed, "影响力操作未能完成。");
        }

        public static string ResolveDomainReason(string reasonOrCode, string fallback = "当前操作未能完成。")
        {
            if (string.IsNullOrWhiteSpace(reasonOrCode))
            {
                return fallback;
            }

            var trimmed = reasonOrCode.Trim();
            if (DomainAndTechnicalCodes.TryGetValue(trimmed, out var mapped))
            {
                return mapped;
            }

            if (RoomReasons.TryGetValue(trimmed, out var roomMapped))
            {
                return roomMapped;
            }

            return SanitizePlayerMessage(trimmed, fallback);
        }

        public static string FormatExceptionForPlayer(string actionLabel, Exception exception)
        {
            var prefix = string.IsNullOrWhiteSpace(actionLabel) ? string.Empty : actionLabel + "：";
            if (exception == null)
            {
                return prefix + "发生未知异常，请重试。";
            }

            if (exception is UnauthorizedAccessException)
            {
                return prefix + "缺少文件或目录访问权限。";
            }

            if (exception is FileNotFoundException || exception is DirectoryNotFoundException)
            {
                return prefix + "未找到所需文件或目录。";
            }

            if (exception is IOException)
            {
                return prefix + "文件读写失败，请检查磁盘空间与占用状态。";
            }

            if (exception is TimeoutException)
            {
                // 联机各阶段已构造干净的中文超时诊断（如“连接超时（最后阶段：…）”），原样透传以便玩家与排障定位。
                var timeoutMessage = exception.Message?.Trim() ?? string.Empty;
                return prefix + (IsCleanPlayerMessage(timeoutMessage) ? timeoutMessage : "操作超时，请检查网络后重试。");
            }

            var message = exception.Message?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(message))
            {
                if (RoomReasons.TryGetValue(message, out var roomMapped))
                {
                    return prefix + roomMapped;
                }

                if (DomainAndTechnicalCodes.TryGetValue(message, out var domainMapped))
                {
                    return prefix + domainMapped;
                }

                if (message.IndexOf("Room is full", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("EnterResponseFull", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("LobbyTooManyPlayers", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + "房间人数已满。";
                }

                if (message.IndexOf("EnterResponseDoesntExist", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + "房间不存在或已关闭，请核对房间号。";
                }

                if (message.IndexOf("EnterResponseBanned", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("EnterResponseNotAllowed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("EnterResponseLimited", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + "无权加入该房间。";
                }

                if (message.IndexOf("InvalidParameters", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + (message.IndexOf("房间", StringComparison.Ordinal) >= 0
                        ? "房间号格式无效，请核对后重试。"
                        : "请求参数无效，请重试。");
                }

                if (message.IndexOf("NotFound", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("DoesntExist", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + "未找到目标房间或资源。";
                }

                if (message.IndexOf("TimedOut", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("Timeout", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return prefix + "连接超时，请检查网络后重试。";
                }

                if (IsCleanPlayerMessage(message))
                {
                    return prefix + message;
                }
            }

            if (exception is InvalidDataException)
            {
                return prefix + "数据格式无效或已损坏。";
            }

            return prefix + "服务异常或连接中断，请查看日志或稍后重试。";
        }

        private static bool IsCleanPlayerMessage(string message) =>
            !string.IsNullOrEmpty(message) && CjkCharRegex.IsMatch(message) && !SdkEnumLeakRegex.IsMatch(message) &&
            message.IndexOf("Exception", StringComparison.Ordinal) < 0 &&
            message.IndexOf("InvalidParameters", StringComparison.OrdinalIgnoreCase) < 0 &&
            message.IndexOf(" at ", StringComparison.Ordinal) < 0;

        private static string SanitizePlayerMessage(string message, string fallback)
        {
            if (PureCodeLikeRegex.IsMatch(message))
            {
                return fallback;
            }

            if (SdkEnumLeakRegex.IsMatch(message))
            {
                return fallback;
            }

            if (!CjkCharRegex.IsMatch(message))
            {
                return fallback;
            }

            return message;
        }
    }
}
