using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation
{
    internal static class EntrepreneurPortraits
    {
        private static readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();

        internal static Texture2D ForPlayer(GameState state, GameStateView visible, int playerId, PlayerColor color)
        {
            // 客户端只使用当前可见投影已公布的归属，不能从候选或其他玩家推断。
            bool enabled = visible == null ? EntrepreneurFlow.Enabled(state)
                : visible.Entrepreneurs?.Enabled == true || !string.IsNullOrEmpty(visible.Entrepreneurs?.Stage)
                    || visible.RuleConfiguration?.ActiveRuleModeIds.Contains("entrepreneur") == true;
            if (!enabled) return ForColor(color);

            string definitionId = visible != null
                ? visible.Entrepreneurs?.Players?.Find(player => player.PlayerId == playerId)?.DefinitionId
                : state?.EntrepreneurSetup?.Players?.Find(player => player.PlayerId == playerId)?.DefinitionId;
            switch (definitionId)
            {
                case "entrepreneur.ability.A01": return Load("A01");
                case "entrepreneur.ability.D09": return Load("D09");
                case "entrepreneur.ability.P09": return Load("P09");
                case "entrepreneur.ability.M13": return Load("M13");
                case "entrepreneur.ability.T09": return Load("T09");
                default: return null;
            }
        }

        internal static Texture2D ForColor(PlayerColor color)
        {
            switch (color)
            {
                case PlayerColor.Red: return Load("A01");
                case PlayerColor.Green: return Load("D09");
                case PlayerColor.Blue: return Load("P09");
                case PlayerColor.Yellow: return Load("M13");
                default: return null;
            }
        }

        private static Texture2D Load(string sourceId)
        {
            if (!textures.TryGetValue(sourceId, out var portrait) || portrait == null)
                textures[sourceId] = portrait = Resources.Load<Texture2D>("EntrepreneurPortraits/" + sourceId);
            return portrait;
        }
    }
}
