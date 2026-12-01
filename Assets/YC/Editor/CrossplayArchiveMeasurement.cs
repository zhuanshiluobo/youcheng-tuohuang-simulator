using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.Application.Sessions;
using YC.Domain.State;
using YC.Infrastructure.Persistence;

namespace YC.Editor
{
    // 手动批处理入口。只读取隔离副本，所有实验在内存中进行。
    public static class CrossplayArchiveMeasurement
    {
        public static void MeasureCounterCost()
        {
            var store = new MatchSaveStore(Environment.GetEnvironmentVariable("YC_CROSSPLAY_ARCHIVE_COPY"));
            var restore = typeof(MatchSaveStore).Assembly.GetType("YC.Presentation.GameSessionBootstrapper", true)
                .GetMethod("RestoreWithValidation");
            var samples = new List<object>();
            string expectedDigest = null;
            // 首次执行只预热。每次均从相同真实档案重新装配，不在前一次动作结果上继续。
            foreach (bool measured in new[] { false, false, true, true, false, true, false, false, true })
            {
                using var scope = new MatchSaveData.ValidationScope();
                var data = store.ReadForResume(3, scope, out _);
                object restored = restore.Invoke(null, new object[] { null, data, scope });
                var session = (GameSession)restored.GetType().GetField("Session").GetValue(restored);
                var command = new YC.Domain.Commands.GameCommand {
                    Kind = YC.Domain.Rules.GameCommandKind.DeployInfluence, PlayerId = session.State.CurrentPlayerId,
                    TargetId = Environment.GetEnvironmentVariable("YC_CROSSPLAY_DEPLOY_SLOT"),
                    CommandId = Environment.GetEnvironmentVariable("YC_CROSSPLAY_COMMAND_ID")
                };
                session.ExecutionTimings.Enabled = measured;
                var timer = Stopwatch.StartNew();
                if (measured) session.ExecutionTimings.Snapshot();
                var result = session.Submit(command);
                if (measured) session.ExecutionTimings.Snapshot();
                timer.Stop();
                if (!result.Succeeded) throw new InvalidOperationException(result.Validation.Reason);
                var digest = RuleStateDigestService.Compute(session.State);
                if (expectedDigest != null && expectedDigest != digest) throw new InvalidDataException("计时开关改变动作结果。");
                if (expectedDigest != null) samples.Add(new { measured, milliseconds = timer.Elapsed.TotalMilliseconds, digest });
                expectedDigest = digest;
            }
            File.WriteAllText(Environment.GetEnvironmentVariable("YC_CROSSPLAY_ARCHIVE_REPORT"),
                JsonConvert.SerializeObject(samples, Formatting.Indented));
        }

        public static void Run()
        {
            string directory = Environment.GetEnvironmentVariable("YC_CROSSPLAY_ARCHIVE_COPY");
            string output = Environment.GetEnvironmentVariable("YC_CROSSPLAY_ARCHIVE_REPORT");
            var store = new MatchSaveStore(directory);
            var times = Stopwatch.StartNew();
            using var validation = new MatchSaveData.ValidationScope();
            var data = store.ReadForResume(3, validation, out _);
            double read = times.Elapsed.TotalMilliseconds;
            var bootstrap = typeof(MatchSaveStore).Assembly.GetType("YC.Presentation.GameSessionBootstrapper", true);
            times.Restart();
            object result = bootstrap.GetMethod("RestoreWithValidation").Invoke(null, new object[] { null, data, validation });
            double restore = times.Elapsed.TotalMilliseconds;
            var session = (GameSession)result.GetType().GetField("Session").GetValue(result);
            var registry = (YC.Domain.Effects.EffectRegistry)result.GetType().GetField("EffectRegistry").GetValue(result);
            var original = JObject.Parse(data.ArchiveJson);
            var restored = JObject.Parse(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(session.State, data.ContentHash)));
            var before = (JObject)original["Snapshot"]["State"];
            var after = (JObject)restored["Snapshot"]["State"];
            var fields = before.Properties().ToDictionary(p => p.Name, p => JToken.DeepEquals(p.Value, after[p.Name]));
            var runtime = (JObject)before["EffectRuntime"];
            var main = (JArray)runtime["MainNodes"];
            var nodes = (JArray)runtime["EffectNodes"];
            var root = main.First(n => (int)n["Status"] == (int)EffectNodeStatus.Completed);
            var ids = new HashSet<string>((root["OrderedChildEffectIds"] ?? new JArray()).Values<string>()) { (string)root["ExecutionEffectId"] };
            int count;
            do {
                count = ids.Count;
                foreach (var n in nodes.Where(n => ids.Contains((string)n["ParentEffectId"]))) ids.Add((string)n["EffectId"]);
            } while (count != ids.Count);
            var subtree = nodes.Where(n => ids.Contains((string)n["EffectId"])).ToArray();
            if (subtree.Length != ids.Count || subtree.Any(n => (int)n["Status"] != (int)EffectNodeStatus.Completed))
                throw new InvalidDataException("选择的子树包含未完成或缺失节点。");
            string mainId = (string)root["NodeId"];
            foreach (var n in subtree) n.Remove();
            root.Remove();
            string shortened = original.ToString(Formatting.None);
            times.Restart();
            var trial = HostRecoveryService.RecoverJson(shortened, registry);
            double trialTime = times.Elapsed.TotalMilliseconds;
            var samples = new List<double>();
            string digest = "";
            for (int i = 0; i < 5; i++)
            {
                times.Restart(); digest = RuleStateDigestService.Compute(session.State); samples.Add(times.Elapsed.TotalMilliseconds);
            }
            // 使用同一原档和实机记录的下一次部署位置，隔离测量事务内部阶段。
            var command = new YC.Domain.Commands.GameCommand {
                Kind = YC.Domain.Rules.GameCommandKind.DeployInfluence, PlayerId = session.State.CurrentPlayerId,
                TargetId = Environment.GetEnvironmentVariable("YC_CROSSPLAY_DEPLOY_SLOT"),
                CommandId = Environment.GetEnvironmentVariable("YC_CROSSPLAY_COMMAND_ID")
            };
            session.ExecutionTimings.Enabled = true;
            var action = session.Submit(command);
            var actionMilliseconds = session.ExecutionTimings.Snapshot()
                .Where(p => p.Key.EndsWith(".ticks") && p.Value > 0)
                .ToDictionary(p => p.Key, p => p.Value * 1000d / Stopwatch.Frequency);
            object losslessRoundTrip = null;
            string expandedDirectory = Environment.GetEnvironmentVariable("YC_CROSSPLAY_LOSSLESS_COPY");
            if (!string.IsNullOrEmpty(expandedDirectory))
            {
                using var expandedValidation = new MatchSaveData.ValidationScope();
                times.Restart();
                var expandedData = new MatchSaveStore(expandedDirectory).ReadForResume(3, expandedValidation, out _);
                double expandedRead = times.Elapsed.TotalMilliseconds;
                times.Restart();
                object expandedResult = bootstrap.GetMethod("RestoreWithValidation").Invoke(null, new object[] { null, expandedData, expandedValidation });
                double expandedRestore = times.Elapsed.TotalMilliseconds;
                var other = (GameSession)expandedResult.GetType().GetField("Session").GetValue(expandedResult);
                bool sameBefore = RuleStateDigestService.Compute(other.State) == digest;
                var next = other.Submit(command);
                var left = JObject.Parse(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(session.State, data.ContentHash)));
                var right = JObject.Parse(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(other.State, data.ContentHash)));
                losslessRoundTrip = new { expandedRead, expandedRestore, sameBefore, next.Succeeded,
                    sameAfter = JToken.DeepEquals(left["Snapshot"]["State"], right["Snapshot"]["State"]),
                    sameRandom = JToken.DeepEquals(left["Snapshot"]["State"]["RandomRuntime"], right["Snapshot"]["State"]["RandomRuntime"]),
                    sameConfirmedHistory = data.GetOrBuildSimulationCheckpointJson() == expandedData.GetOrBuildSimulationCheckpointJson(),
                    sameContinuation = data.ContinuationJson == expandedData.ContinuationJson };
            }
            var recoveryCore = typeof(HostRecoveryService).GetMethod("RecoverJsonCore", BindingFlags.Static | BindingFlags.NonPublic);
            var projectedRecovery = new List<object>();
            foreach (bool projected in new[] { true, false, false, true })
            {
                times.Restart();
                var attempt = (HostRecoveryResult)recoveryCore.Invoke(null, new object[] { data.ArchiveJson, registry, null, null, projected, false });
                double milliseconds = times.Elapsed.TotalMilliseconds;
                projectedRecovery.Add(new { projected, milliseconds, attempt.Succeeded, attempt.Diagnostic,
                    sameDigest = attempt.Succeeded && RuleStateDigestService.Compute(attempt.State) == digest });
            }
            File.WriteAllText(output, JsonConvert.SerializeObject(new {
                data.GameId, data.ContentHash, data.Round, read, restore, fields, digest, digestMilliseconds = samples, projectedRecovery,
                action.Succeeded, action.Validation.Reason, actionMilliseconds, losslessRoundTrip,
                archiveBytes = System.Text.Encoding.UTF8.GetByteCount(data.ArchiveJson), archiveBytesAfterRemoval = System.Text.Encoding.UTF8.GetByteCount(shortened),
                mainNodes = main.Count + 1, effectNodes = nodes.Count + subtree.Length, mainId, removedEffects = ids,
                removalSucceeded = trial.Succeeded, trial.FaultCode, trial.Diagnostic, rejectedOrRecoveredMilliseconds = trialTime
            }, Formatting.Indented));
        }
    }
}
