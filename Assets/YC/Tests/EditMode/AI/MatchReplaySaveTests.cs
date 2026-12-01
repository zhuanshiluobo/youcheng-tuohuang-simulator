using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode.AI
{
    public sealed class MatchReplaySaveTests
    {
        private string tempDir;
        private static Type StoreType => Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
        private static object CreateStore(string root) => Activator.CreateInstance(StoreType, root);
        private static void SaveToSlot(object store, MatchSaveData data, int slot) =>
            ((Task)StoreType.GetMethod("SaveAsync").Invoke(store, new object[] { data, slot })).GetAwaiter().GetResult();
        private static MatchSaveData ReadForResumeSlot(object store, int slot) =>
            (MatchSaveData)StoreType.GetMethod("ReadForResume").Invoke(store, new object[] { slot, null, null });
        private static (bool Exists, MatchSaveData Data) GetPreviewAt(object store, int index)
        {
            var list = ((IEnumerable)StoreType.GetMethod("ListPreviews").Invoke(store, null)).Cast<object>().ToList();
            var item = list[index];
            bool exists = (bool)item.GetType().GetField("Exists").GetValue(item);
            var data = (MatchSaveData)item.GetType().GetField("Data").GetValue(item);
            return (exists, data);
        }

        [SetUp]
        public void SetUp()
        {
            tempDir = Path.Combine(Path.GetTempPath(), "NoMadCity_ReplayTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Test]
        public void LegacySaveWithoutReplayFieldsLoadsAndValidatesCleanly()
        {
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1234,
                FastMode = true
            });

            var export = headless.Session.CaptureStableSavePoint();
            var source = export.Archive.Snapshot.State;
            var save = new MatchSaveData
            {
                SavedUtcTicks = DateTime.UtcNow.Ticks,
                Mode = LaunchMode.Local,
                LocalPlayerId = 1,
                MapId = source.MapId,
                GameId = source.GameId,
                Round = source.Round,
                ContentHash = source.ContentPackHash,
                Seats = source.Players.Select(p => new MatchSaveSeat
                {
                    PlayerId = p.PlayerId,
                    Color = p.Color,
                    PlayerName = p.Name
                }).ToList(),
                Preview = MatchSaveData.CreatePreviewFromState(source),
                ArchiveJson = HostRecoveryService.SerializeArchive(export.Archive),
                ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(export.Continuation),
                ReplayCommandsJson = null,
                BotStateJson = null
            };

            var store = CreateStore(tempDir);
            SaveToSlot(store, save, 0);
            var loaded = ReadForResumeSlot(store, 0);

            Assert.That(loaded.GameId, Is.EqualTo(source.GameId));
            Assert.That(loaded.ReplayCommandsJson, Is.Null.Or.Empty);
            Assert.That(loaded.BotStateJson, Is.Null.Or.Empty);

            var preview0 = GetPreviewAt(store, 0);
            Assert.That(preview0.Exists, Is.True);
            Assert.That(preview0.Data.ReplayCommandsJson, Is.Null.Or.Empty);
            Assert.That(preview0.Data.BotStateJson, Is.Null.Or.Empty);
        }

        [Test]
        public void ReplayCommandsSurviveSaveLoadRelayAndVerifyIdenticalState()
        {
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 4321,
                GameId = "replay_relay_test_4321",
                FastMode = true
            });

            var recorder = new MatchCommandReplayRecorder();
            recorder.Reset(headless.Session.State.GameId);
            headless.Session.CommandCommitted += (cmd, round, rev) => recorder.Record(cmd, "bot", round, rev);

            // 提交首批若干命令（跳过开局预览等）
            var openPreviews = headless.Session.State.EffectRuntime.InteractionRequests
                .Where(r => r.Status == "open" && r.InteractionTypeId == EntrepreneurFlow.PreviewInteraction)
                .ToList();
            foreach (var req in openPreviews)
            {
                var cmd = new GameCommand
                {
                    PlayerId = req.AnsweringPlayerId,
                    Kind = GameCommandKind.AnswerInteraction,
                    OptionIds = new List<string> { req.CandidateIds[0] },
                    Parameters = new Dictionary<string, string>
                    {
                        ["interactionId"] = req.GetStableInteractionId(),
                        ["expectedRevision"] = req.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    }
                };
                Assert.That(headless.Session.Submit(cmd).Succeeded, Is.True);
            }

            int midCount = recorder.Count;
            Assert.That(midCount, Is.GreaterThanOrEqualTo(4));

            var midExport = headless.Session.CaptureStableSavePoint();
            var midState = midExport.Archive.Snapshot.State;
            var midSave = new MatchSaveData
            {
                SavedUtcTicks = DateTime.UtcNow.Ticks,
                Mode = LaunchMode.Local,
                LocalPlayerId = 1,
                MapId = midState.MapId,
                GameId = midState.GameId,
                Round = midState.Round,
                ContentHash = midState.ContentPackHash,
                Seats = midState.Players.Select(p => new MatchSaveSeat { PlayerId = p.PlayerId, Color = p.Color, PlayerName = p.Name }).ToList(),
                Preview = MatchSaveData.CreatePreviewFromState(midState),
                ArchiveJson = HostRecoveryService.SerializeArchive(midExport.Archive),
                ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(midExport.Continuation),
                ReplayCommandsJson = recorder.Serialize()
            };

            var store = CreateStore(tempDir);
            SaveToSlot(store, midSave, 1);
            var loadedMid = ReadForResumeSlot(store, 1);

            // 模拟读档续局并继续接力录制一条命令
            var resumed = HeadlessMatchSessionFactory.ReplayFromSave(loadedMid, fastMode: true);
            var relayRecorder = new MatchCommandReplayRecorder();
            relayRecorder.SeedFromJson(loadedMid.ReplayCommandsJson, resumed.Session.State.GameId);
            resumed.Session.CommandCommitted += (cmd, round, rev) => relayRecorder.Record(cmd, "bot", round, rev);

            var nextReq = resumed.Session.State.EffectRuntime.InteractionRequests.First(r => r.Status == "open");
            var nextCmd = new GameCommand
            {
                PlayerId = nextReq.AnsweringPlayerId,
                Kind = GameCommandKind.AnswerInteraction,
                OptionIds = new List<string> { nextReq.CandidateIds[0] },
                Parameters = new Dictionary<string, string>
                {
                    ["interactionId"] = nextReq.GetStableInteractionId(),
                    ["expectedRevision"] = nextReq.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }
            };
            Assert.That(resumed.Session.Submit(nextCmd).Succeeded, Is.True);
            Assert.That(relayRecorder.Count, Is.EqualTo(midCount + 1));

            var parsed = MatchCommandReplayRecorder.Parse(relayRecorder.Serialize());
            Assert.That(parsed.Commands.Select(c => c.Seq), Is.EqualTo(Enumerable.Range(1, midCount + 1).Select(x => (long)x)));

            // 用最终存档从第 0 步重放校验一致性
            var finalExport = resumed.Session.CaptureStableSavePoint();
            var finalState = finalExport.Archive.Snapshot.State;
            var finalSave = new MatchSaveData
            {
                SavedUtcTicks = DateTime.UtcNow.Ticks,
                Mode = LaunchMode.Local,
                LocalPlayerId = 1,
                MapId = finalState.MapId,
                GameId = finalState.GameId,
                Round = finalState.Round,
                ContentHash = finalState.ContentPackHash,
                Seats = finalState.Players.Select(p => new MatchSaveSeat { PlayerId = p.PlayerId, Color = p.Color, PlayerName = p.Name }).ToList(),
                Preview = MatchSaveData.CreatePreviewFromState(finalState),
                ArchiveJson = HostRecoveryService.SerializeArchive(finalExport.Archive),
                ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(finalExport.Continuation),
                ReplayCommandsJson = relayRecorder.Serialize()
            };

            var verify = MatchReplayVerifier.Verify(finalSave);
            Assert.That(verify.Succeeded, Is.True, verify.Diagnostic);
            Assert.That(verify.ReplayedCommandCount, Is.EqualTo(midCount + 1));
        }
    }
}
