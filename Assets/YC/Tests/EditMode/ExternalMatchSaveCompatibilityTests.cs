using System;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Effects;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;
using YC.Tests.EditMode.ExpansionRules;

namespace YC.Tests.EditMode
{
    public sealed class ExternalMatchSaveCompatibilityTests
    {
        [Test, Explicit("通过 YC_MATCH_SAVE_INPUT 指定待检查存档；只读复制后执行隔离恢复，不计真实联机验收。")]
        public void SavedHostAndColdClientsRestoreTheSameStateWithoutChangingOriginal() => CheckRestore(false);

        [Test, Explicit("通过 YC_MATCH_SAVE_INPUT 提供联机存档副本，验证其他原玩家接任房主。")]
        public void AnotherSavedPlayerCanHostAndRestoreAllColdClients() => CheckRestore(true);

        private static void CheckRestore(bool changeHost)
        {
            string input = Environment.GetEnvironmentVariable("YC_MATCH_SAVE_INPUT");
            Assert.That(File.Exists(input), Is.True, "未指定可读的存档文件。");
            string originalHash = IsolatedTestArtifacts.FileHash(input);
            var evidence = IsolatedTestArtifacts.BeginCase();
            try
            {
                var directory = Path.Combine(evidence.InputsDirectory, "只读存档副本");
                Directory.CreateDirectory(directory);
                File.Copy(input, Path.Combine(directory, "auto-1.json"), false);
                var storeType = Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
                var store = Activator.CreateInstance(storeType, new object[] { directory });
                var save = (MatchSaveData)storeType.GetMethod("Read").Invoke(store, new object[] { 3 });
                int hostId = save.LocalPlayerId;
                GameSession host;
                EffectRegistry registry;
                if (changeHost)
                {
                    var other = save.Seats.First(s => s.PlayerId != save.LocalPlayerId);
                    var options = ResumeRoomOptions.FromSave(save);
                    if (other.OperatorId?.StartsWith("steam:", StringComparison.Ordinal) == true)
                        options = EosSeatAdmission.SelectResumeHost(options, null, ulong.Parse(other.OperatorId.Substring(6)));
                    else if (other.OperatorId?.StartsWith("eos:", StringComparison.Ordinal) == true)
                        options = EosSeatAdmission.SelectResumeHost(options, other.OperatorId, 0);
                    else
                        options = options.ForHost(s => s.SteamId == other.SteamId);
                    var room = new RoomState { RoomId = "resume-fixture" };
                    var caps = new MatchSaveResumeTests.Capabilities(save.ContentHash);
                    options.ApplyTo(room, options.HostSeat.ToSeat(), caps);
                    MatchSaveResumeTests.StartResumeRoom(room, new RoomConfigurationService(caps));
                    host = MatchSaveResumeTests.RestoreStartedHost(room, save, out registry);
                    hostId = other.PlayerId;
                    Assert.That(host.View.ViewerPlayerId, Is.EqualTo(hostId));
                }
                else
                {
                    var bootstrap = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
                    var built = bootstrap.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { null, save });
                    host = (GameSession)built.GetType().GetField("Session").GetValue(built);
                    registry = (EffectRegistry)built.GetType().GetField("EffectRegistry").GetValue(built);
                }
                var state = host.State;
                Assert.That(state.GameId, Is.EqualTo(save.GameId));
                Assert.That(state.Round, Is.EqualTo(save.Round));
                Assert.That(state.EffectRuntime.Status, Is.Not.EqualTo(EffectRuntimeStatus.PausedFault));
                string digest = RuleStateDigestService.Compute(state);
                int clients = 0;
                if (save.Mode == LaunchMode.Host)
                {
                    var baseline = save.ReadRecoveryBaseline();
                    Assert.That(digest, Is.EqualTo(baseline.RuleStateDigest));
                    string checkpointJson = save.GetOrBuildSimulationCheckpointJson();
                    if (changeHost)
                    {
                        var coordinator = DeterministicSimulationCoordinator.FromConfirmedRecovery(host,
                            MatchSaveData.OptionsFor(baseline, true, hostId), baseline, state);
                        coordinator.CompleteConfirmedRecovery(true);
                        Assert.That(coordinator.LastAppliedSequence, Is.EqualTo(baseline.ConfirmedGlobalSequence));
                        Assert.That(coordinator.SessionOptions.LocalPlayerId, Is.EqualTo(hostId));
                    }
                    var identity = new SimulationCheckpointEnvelope {
                        ProtocolVersion = SimulationCheckpointEnvelope.WindowSavedProtocolVersion,
                        WindowExecutionVersion = WindowExecutionGrant.Version,
                        RequestContractVersion = OperationCommandProtocol.RequestContractVersion,
                        Purpose = SimulationCheckpointEnvelope.SavedSimulation, GameId = save.GameId,
                        ContentPackHash = save.ContentHash, CheckpointId = baseline.CheckpointId,
                        SimulationEpoch = baseline.SimulationEpoch, SourceSimulationEpoch = baseline.SourceSimulationEpoch,
                        MembershipVersion = baseline.MembershipVersion, GlobalCommandSequence = baseline.ConfirmedGlobalSequence
                    };
                    var transfer = SimulationCheckpointTransfer.Encode(identity, checkpointJson);
                    Console.WriteLine($"确认指令序号={baseline.ConfirmedGlobalSequence}，检查点原文={transfer.Envelope.DecodedByteCount} 字节，压缩后={transfer.Envelope.EncodedByteCount} 字节");
                    Console.WriteLine($"保存时房主={save.LocalPlayerId}，本次房主={hostId}");
                    foreach (var seat in save.Seats.Where(seat => seat.PlayerId != hostId))
                    {
                        var receiver = new SimulationCheckpointTransfer.Assembler(identity);
                        string received = null;
                        foreach (var part in transfer.Split())
                            Assert.That(receiver.TryAppendReliable(part.Envelope, part.Offset, part.Payload, out received, out var fault), Is.True, fault);
                        Assert.That(received == checkpointJson, Is.True, "客户端必须收到完整的原始检查点。");
                        var initial = GameLaunchStateFactory.CreateInitialState(LaunchMode.Client, seat.PlayerId,
                            save.Seats.Select(value => value.ToSeat()).ToList(), state.RuleConfiguration,
                            state.EventDeckSeed, state.SetupRecipe, state.ContentDefinitions, state.LaunchPlayerOrder,
                            state.GameId, state.RandomRuntime);
                        var client = new GameSession(initial);
                        var installer = new SavedSimulationCheckpointInstaller(client, registry, GameStateViewer.Player(seat.PlayerId),
                            MatchSaveData.OptionsFor(baseline, false, seat.PlayerId), baseline.CheckpointId, baseline.MetadataDigest);
                        Assert.That(installer.TryInstall(baseline.CheckpointId, received, out var result), Is.True, result.Diagnostic);
                        installer.Coordinator.CompleteConfirmedRecovery(true);
                        Assert.That(RuleStateDigestService.Compute(client.State), Is.EqualTo(digest), "客户端恢复状态必须与房主一致。");
                        clients++;
                    }
                }
                string resultText = $"原档哈希={originalHash}\nGameId={state.GameId}\n回合={state.Round}\n行动轮={state.ActionRound}\n当前玩家={state.CurrentPlayerId}\n内容哈希={state.ContentPackHash}\n客户端恢复数={clients}\n恢复状态摘要={digest}\n范围=只读副本的规则恢复与检查点安装，不计真实 Steam 房间验收。";
                Console.WriteLine(resultText);
                evidence.WriteLabeledText("实际存档兼容性结果", resultText);
            }
            finally
            {
                Assert.That(IsolatedTestArtifacts.FileHash(input), Is.EqualTo(originalHash), "原存档不得被检查过程改写。");
                evidence.Finish();
            }
        }
    }
}
