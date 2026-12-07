using System;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Domain.Presentation
{
    /// <summary>统一对局阶段、核心规则模式与扩展包显示名目录；支持注入外部 DIY 目录解析扩展显示名。</summary>
    public static class PhaseDisplayCatalog
    {
        public static string GetPhaseName(GamePhase phase, int actionRound = 0)
        {
            switch (phase)
            {
                case GamePhase.Setup: return "准备";
                case GamePhase.Entrance: return "入场";
                case GamePhase.RoundStart: return "回合开始";
                case GamePhase.CharacterCover: return "盖放角色牌";
                case GamePhase.ActionRound1: return "第一行动轮";
                case GamePhase.ActionRound2: return "第二行动轮";
                case GamePhase.ResourceCollection: return "采集";
                case GamePhase.Cleanup: return "收尾";
                case GamePhase.FinalScoring: return "最终计分";
                case GamePhase.GameOver: return "终局";
                default: return actionRound > 0 ? "行动轮 " + actionRound : "进行中";
            }
        }

        public static string GetRuleModeName(string modeId, bool compact = false, Func<string, string> externalResolver = null)
        {
            if (string.IsNullOrWhiteSpace(modeId))
            {
                return compact ? "标准" : "标准模式";
            }

            switch (modeId)
            {
                case "standard": return compact ? "标准" : "标准模式";
                case "entrepreneur": return "企业家";
                default:
                    var resolved = externalResolver?.Invoke(modeId);
                    return !string.IsNullOrWhiteSpace(resolved) ? resolved : modeId;
            }
        }

        public static string GetExpansionName(string expansionId, Func<string, string> externalResolver = null)
        {
            if (string.IsNullOrWhiteSpace(expansionId))
            {
                return string.Empty;
            }

            switch (expansionId)
            {
                case "core": return "基础";
                case "enterprise": return "企业";
                case "infected": return "感染者";
                default:
                    var resolved = externalResolver?.Invoke(expansionId);
                    return !string.IsNullOrWhiteSpace(resolved) ? resolved : expansionId;
            }
        }
    }
}
