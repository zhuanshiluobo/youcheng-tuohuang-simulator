using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using YC.Domain.Commands;
using YC.Domain.Rules;

namespace YC.Application.Sessions
{
    [Serializable]
    public sealed class MatchReplayCommandEntryDto
    {
        public long Seq;
        public string Actor = "human";
        public int Round;
        public int StateRevision;
        public GameCommandDto Command;
    }

    [Serializable]
    public sealed class MatchReplayCommandLogDto
    {
        public int SchemaVersion = 1;
        public string GameId = string.Empty;
        public List<MatchReplayCommandEntryDto> Commands = new List<MatchReplayCommandEntryDto>();
    }

    /// <summary>
    /// 轻量级单局命令录像记录器：仅记录成功执行的正式命令序列，支持读档接力与按 CommandId 幂等去重。
    /// 不参与状态哈希、网络恢复基线或常规读档热路径。
    /// </summary>
    public sealed class MatchCommandReplayRecorder
    {
        private readonly object gate = new object();
        private readonly List<MatchReplayCommandEntryDto> entries = new List<MatchReplayCommandEntryDto>();
        private readonly HashSet<string> recordedCommandIds = new HashSet<string>(StringComparer.Ordinal);
        private string gameId = string.Empty;
        private long nextSeq = 1;

        public int Count
        {
            get { lock (gate) return entries.Count; }
        }

        public void Reset(string currentGameId)
        {
            lock (gate)
            {
                gameId = currentGameId ?? string.Empty;
                entries.Clear();
                recordedCommandIds.Clear();
                nextSeq = 1;
            }
        }

        public void SeedFromJson(string replayCommandsJson, string currentGameId)
        {
            lock (gate)
            {
                Reset(currentGameId);
                if (string.IsNullOrWhiteSpace(replayCommandsJson))
                {
                    return;
                }

                var parsed = JsonConvert.DeserializeObject<MatchReplayCommandLogDto>(replayCommandsJson);
                if (parsed?.Commands == null)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(parsed.GameId) && !string.IsNullOrEmpty(gameId) &&
                    !string.Equals(parsed.GameId, gameId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("命令录像与当前对局 GameId 不一致。");
                }

                long maxSeq = 0;
                foreach (var entry in parsed.Commands.Where(e => e != null && e.Command != null).OrderBy(e => e.Seq))
                {
                    var clone = new MatchReplayCommandEntryDto
                    {
                        Seq = entry.Seq > maxSeq ? entry.Seq : maxSeq + 1,
                        Actor = string.IsNullOrEmpty(entry.Actor) ? "human" : entry.Actor,
                        Round = entry.Round,
                        StateRevision = entry.StateRevision,
                        Command = entry.Command.ToCommand() is GameCommand cmd ? GameCommandDto.FromCommand(cmd) : null
                    };
                    if (!string.IsNullOrEmpty(clone.Command?.CommandId) && !recordedCommandIds.Add(clone.Command.CommandId))
                    {
                        continue;
                    }
                    entries.Add(clone);
                    if (clone.Seq > maxSeq) maxSeq = clone.Seq;
                }
                nextSeq = maxSeq + 1;
            }
        }

        public bool Record(GameCommand command, string actor, int round, int stateRevision)
        {
            if (command == null) return false;
            return Record(GameCommandDto.FromCommand(command), actor, round, stateRevision);
        }

        public bool Record(GameCommandDto commandDto, string actor, int round, int stateRevision)
        {
            if (commandDto == null) return false;
            lock (gate)
            {
                if (!string.IsNullOrEmpty(commandDto.CommandId) && !recordedCommandIds.Add(commandDto.CommandId))
                {
                    return false;
                }

                var copy = GameCommandDto.FromCommand(commandDto.ToCommand());
                entries.Add(new MatchReplayCommandEntryDto
                {
                    Seq = nextSeq++,
                    Actor = string.IsNullOrEmpty(actor) ? "human" : actor,
                    Round = round,
                    StateRevision = stateRevision,
                    Command = copy
                });
                return true;
            }
        }

        public string Serialize()
        {
            lock (gate)
            {
                if (entries.Count == 0) return null;
                var dto = new MatchReplayCommandLogDto
                {
                    SchemaVersion = 1,
                    GameId = gameId,
                    Commands = entries.Select(e => new MatchReplayCommandEntryDto
                    {
                        Seq = e.Seq,
                        Actor = e.Actor,
                        Round = e.Round,
                        StateRevision = e.StateRevision,
                        Command = e.Command == null ? null : GameCommandDto.FromCommand(e.Command.ToCommand())
                    }).ToList()
                };
                return JsonConvert.SerializeObject(dto, Formatting.None);
            }
        }

        public static MatchReplayCommandLogDto Parse(string replayCommandsJson)
        {
            if (string.IsNullOrWhiteSpace(replayCommandsJson))
            {
                return new MatchReplayCommandLogDto();
            }
            return JsonConvert.DeserializeObject<MatchReplayCommandLogDto>(replayCommandsJson) ?? new MatchReplayCommandLogDto();
        }

        public static string InferActor(GameCommand command)
        {
            if (command?.Parameters != null &&
                command.Parameters.TryGetValue("yc_actor", out var explicitActor) &&
                !string.IsNullOrWhiteSpace(explicitActor))
            {
                return explicitActor;
            }
            return "human";
        }

        public static List<CommandResult> ReplayIntoSession(GameSession session, string replayCommandsJson)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            var log = Parse(replayCommandsJson);
            var results = new List<CommandResult>(log.Commands.Count);
            foreach (var entry in log.Commands.OrderBy(c => c.Seq))
            {
                if (entry?.Command == null) continue;
                var cmd = entry.Command.ToCommand();
                var res = session.Submit(cmd);
                results.Add(res);
                if (!res.Succeeded)
                {
                    throw new InvalidOperationException(
                        $"命令录像重放失败 Seq={entry.Seq} Kind={cmd.Kind} Player={cmd.PlayerId}: {res.Validation?.ErrorCode} {res.Validation?.Reason}");
                }
            }
            return results;
        }
    }
}
