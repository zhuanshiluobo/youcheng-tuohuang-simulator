using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode
{
    // 隔离存读档协议验收，不替代可见独立程序的正常流程验收。
    public sealed class MatchSaveResumeTests
    {
        [Test]
        public void ImportedSaveWindowAndEntryButtonsHaveValidPrefabReferences()
        {
            foreach (var path in new[] { "Assets/YC/Presentation/Resources/MatchSaveWindow.prefab",
                "Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/GenericWindow.prefab",
                "Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/MatchSaveDeleteConfirmation.prefab" })
            {
                var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(path);
                Assert.That(prefab, Is.Not.Null, path);
                foreach (var transform in prefab.GetComponentsInChildren<UnityEngine.Transform>(true))
                    Assert.That(transform.GetComponents<UnityEngine.Component>().All(c => c != null), Is.True, path + ":" + transform.name);
            }
            CheckButton("Assets/YC/Presentation/Prefabs/StartMenu/StartMenuRoot.prefab", "StartMenuRoomPanelView", "resumeSeatsButton");
            CheckButton("Assets/YC/Presentation/Prefabs/Gameplay/InGame/InGameSettingsMenu.prefab", "GameSettingsMenuView", "saveGameButton");
        }
        private static void CheckButton(string path, string name, string field)
        {
            var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(path);
            var type = Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
            var component = prefab.GetComponentInChildren(type, true);
            Assert.That(type.GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(component), Is.Not.Null, path + ":" + field);
        }
        public static MatchSaveData FromSession(GameSession session, LaunchMode mode, int playerId)
        {
            var point = session.ExportConfirmedRecoveryPoint(session.EnableConfirmedRecoveryCapture());
            return FromArchive(point.Archive, point.Continuation, mode, playerId);
        }
        public static MatchSaveData FromCheckpoint(SimulationRecoveryCheckpointDto checkpoint, int playerId)
        {
            var data = FromArchive(checkpoint.Archive, checkpoint.Continuation, LaunchMode.Host, playerId);
            data.SimulationBaselineJson = SimulationConfirmedRecoveryInstaller.SerializeBaseline(checkpoint.Baseline);
            data.SimulationCheckpointJson = null;
            data.Validate(); return data;
        }
        private static MatchSaveData FromArchive(HostSessionArchiveDto archive, GameSessionLogContinuationDto continuation, LaunchMode mode, int local)
        {
            var state = archive.Snapshot.State;
            return new MatchSaveData { SavedUtcTicks = DateTime.UtcNow.Ticks, Mode = mode, LocalPlayerId = local,
                HostSteamId = (ulong)(100 + local), MapId = state.MapId, GameId = state.GameId, Round = state.Round,
                ContentHash = state.ContentPackHash, ArchiveJson = HostRecoveryService.SerializeArchive(archive),
                ContinuationJson = SimulationConfirmedRecoveryInstaller.SerializeContinuation(continuation),
                Preview = MatchSaveData.CreatePreviewFromState(state),
                Seats = state.Players.Select(p => new MatchSaveSeat { PlayerId = p.PlayerId, Color = p.Color,
                    PlayerName = p.Name, SteamId = (ulong)(100 + p.PlayerId), OperatorId = "operator-" + p.PlayerId }).ToList() };
        }
        public static GameSession Restore(MatchSaveData data)
        {
            var type = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
            var result = type.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { null, data });
            return (GameSession)result.GetType().GetField("Session").GetValue(result);
        }

        [TestCase(1)]
        [TestCase(2)]
        public void LocalRestoreKeepsCurrentHotseatRequestVisibleAcrossAnswers(int firstPlayer)
        {
            // 隔离回归：使用正式开局和恢复入口，检查实际界面读端口；不计作可见程序验收。
            var contextType = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp", true);
            var bootstrapper = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
            var mobileType = Type.GetType("YC.Presentation.MobileCityInteractionController, Assembly-CSharp", true);
            var instance = contextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var previous = instance.GetValue(null);
            var setter = instance.GetSetMethod(true);
            UnityEngine.GameObject contextObject = null, mobileObject = null;
            try
            {
                setter.Invoke(null, new object[] { null });
                contextObject = new UnityEngine.GameObject("本地读档视角回归");
                var context = contextObject.AddComponent(contextType);
                var seats = Enumerable.Range(1, 3).Select(id => new PlayerSeat { PlayerId = id,
                    PlayerName = "玩家" + id, Color = RoomConfigurationService.GetSeatColor(id - 1) }).ToList();
                var order = new[] { firstPlayer }.Concat(Enumerable.Range(1, 3).Where(id => id != firstPlayer)).ToList();
                var configuration = new GameRuleConfiguration { MapId = YC.Domain.Maps.StaticMapDefinitions.ThreePlayerMapId,
                    PlayerCount = 3, OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                    EnabledExpansionIds = new List<string> { "core" } };
                contextType.GetMethod("ConfigureNewLocal").Invoke(context,
                    new object[] { 1, "local-save-regression", seats, configuration, 42, order });
                var built = bootstrapper.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { context, false, false });
                var original = (GameSession)built.GetType().GetField("Session").GetValue(built);
                var restored = Restore(FromSession(original, LaunchMode.Local, 1));
                Assert.That(RuleStateDigestService.Compute(restored.State), Is.EqualTo(RuleStateDigestService.Compute(original.State)));

                mobileObject = new UnityEngine.GameObject("本地读档界面读端口");
                mobileObject.SetActive(false);
                var mobile = mobileObject.AddComponent(mobileType);
                mobileType.GetField("session", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(mobile, restored);
                for (int step = 0; step < 3; step++)
                {
                    int player = restored.State.CurrentPlayerId;
                    mobileType.GetMethod("SetLocalViewer", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(mobile, new object[] { player });
                    var visible = (GameStateView)mobileType.GetMethod("VisibleSaleState", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(mobile, null);
                    Assert.That(visible, Is.Not.Null, "读档后的热座当前玩家必须取得最新可见状态，步骤 " + step);
                    Assert.That(visible.ViewerPlayerId, Is.EqualTo(player));
                    var request = restored.State.EffectRuntime.InteractionRequests.First(r => r.Status == "open" && r.AnsweringPlayerId == player);
                    Assert.That(visible.Interactions.Any(r => r.InteractionId == request.GetStableInteractionId()), Is.True);
                    var answer = DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(restored, player, "local-resume-answer-" + step);
                    var result = restored.Submit(answer);
                    Assert.That(result.Succeeded, Is.True, result.Validation?.Reason);
                }
            }
            finally
            {
                if (mobileObject != null) UnityEngine.Object.DestroyImmediate(mobileObject);
                if (contextObject != null) UnityEngine.Object.DestroyImmediate(contextObject);
                setter.Invoke(null, new[] { previous });
            }
        }
        internal static MatchSaveData Save(int localPlayer = 3)
        {
            var sessions = DeterministicSimulationCoordinatorTests.CreateFormalSessions(out _, true);
            var host = new DeterministicSimulationCoordinator(sessions[0],
                DeterministicSimulationSessionOptions.CreateInitial(true, 3, sessions[0], new[] { 1, 2, 3 }));
            host.Begin();
            Assert.That(host.TryCreateSaveCheckpoint(out var checkpoint, out var result), Is.True, result.Reason);
            return FromCheckpoint(checkpoint, localPlayer);
        }
        [TestCase(1)]
        [TestCase(3)]
        public void LocalResumeReturnsOriginalSeatAndAssignsSubstituteOnlyToAbsentSeat(int hostPlayerId)
        {
            var save = Save(1);
            foreach (var seat in save.Seats) seat.SteamId = LocalMirrorIdentity.ForPlayer(seat.PlayerId);
            save.HostSteamId = LocalMirrorIdentity.ForPlayer(1); save.LocalTestNetwork = true;
            using var service = new NetworkRoomService(false, new Capabilities(save.ContentHash));
            var resume = ResumeRoomOptions.FromSave(save).ForHost(s => s.OperatorId == "operator-" + hostPlayerId);
            var room = service.CreateRoom("房主", 3, resume, resume.HostSeat.OperatorId);
            Assert.That(room.HostPlayerId, Is.EqualTo(hostPlayerId));
            Assert.That(room.Seats.Single(s => s.LobbyMemberPresent).PlayerId, Is.EqualTo(hostPlayerId));
            if (hostPlayerId != 1)
            {
                var formerHost = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter()) { OperatorId = "operator-1" };
                Assert.That(service.AssignSeat("原房主", formerHost), Is.EqualTo(1));
            }
            var original = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter())
            { OperatorId = "operator-2", PlayerName = "原玩家" };
            Assert.That(service.AssignSeat(original.PlayerName, original), Is.EqualTo(2));
            var substitute = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter())
            { OperatorId = "substitute", PlayerName = "替补" };
            Assert.That(service.AssignSeat(substitute.PlayerName, substitute), Is.Zero);
            Assert.Throws<InvalidOperationException>(() => service.AssignResumeSeat("substitute", 2));
            var duplicate = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter())
            { OperatorId = "substitute" };
            Assert.That(service.AssignSeat("重复", duplicate), Is.EqualTo(-1));
            service.RemoveClientConnection(duplicate);
            Assert.That(service.GetCurrentRoom().WaitingMembers.Count, Is.EqualTo(1));
            service.RemoveClientConnection(original);
            Assert.That(service.GetCurrentRoom().Seats.Single(s => s.PlayerId == 2).LobbyMemberPresent, Is.False);
            service.AssignResumeSeat("substitute", 2);
            Assert.That(substitute.PlayerId, Is.EqualTo(2));
            Assert.That(service.GetCurrentRoom().Seats.Single(s => s.PlayerId == 2).OperatorId, Is.EqualTo("substitute"));
            Assert.That(service.GetCurrentRoom().WaitingMembers, Is.Empty);
            Assert.That(service.TryResolveIdentityTicket(substitute.IdentityTicket, out int playerId), Is.True);
            Assert.That(playerId, Is.EqualTo(2));
        }
#if UNITY_EDITOR_WIN
        [TestCase("eos:substitute", "eos:original-1", 0u)]
        [TestCase("steam:76561198000000001", "eos:other-device", 303u)]
        [TestCase("eos:substitute", "eos:original-3", 0u)]
        public void EosResumeWaitsForHostAssignmentThenLaunchesWithSavedSeat(string memberId, string eosIdentity, uint steamAccount)
        {
            var save = Save(1);
            var savedRoom = ResumeRoomOptions.FromSave(save);
            foreach (var saved in savedRoom.Seats)
                saved.OperatorId = steamAccount != 0 && saved.PlayerId == 3 ? "steam:303" : "eos:original-" + saved.PlayerId;
            var caps = new Capabilities(save.ContentHash);
            var room = new RoomState { RoomId = "resume-room" };
            var serviceType = Type.GetType("YC.Infrastructure.Multiplayer.EosRoomService, Assembly-CSharp", true);
            Assert.Throws<InvalidOperationException>(() => EosSeatAdmission.SelectResumeHost(savedRoom, "eos:unknown", 400UL));
            var resume = EosSeatAdmission.SelectResumeHost(savedRoom, eosIdentity, steamAccount);
            if (steamAccount != 0)
                Assert.That(EosSeatAdmission.SelectResumeHost(savedRoom, "eos:original-1", steamAccount).HostPlayerId, Is.EqualTo(1));
            int hostId = eosIdentity == "eos:original-1" ? 1 : 3;
            Assert.That(resume.HostPlayerId, Is.EqualTo(hostId));
            Assert.That(savedRoom.HostPlayerId, Is.EqualTo(1));
            resume.ApplyTo(room, resume.HostSeat.ToSeat(), caps);
            Assert.That(EosSeatAdmission.ResumePeerIdentity(room, "steam:unknown", "eos:original-1"), Is.EqualTo("eos:original-1"));
            var runtimeType = Type.GetType("YC.Infrastructure.Multiplayer.MirrorNetworkRuntime, Assembly-CSharp", true);
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
            var root = new UnityEngine.GameObject();
            root.SetActive(false);
            try
            {
                var runtime = root.AddComponent(runtimeType);
                IResumableOnlineRoomService Service(bool host, string identity)
                {
                    var service = (IResumableOnlineRoomService)Activator.CreateInstance(serviceType, fields, null, new object[] { caps }, null);
                    serviceType.GetField("host", fields).SetValue(service, host);
                    serviceType.GetField("runtime", fields).SetValue(service, runtime);
                    serviceType.GetField("localIdentity", fields).SetValue(service, identity);
                    serviceType.GetField("expectedRoomId", fields).SetValue(service, room.RoomId);
                    if (host) serviceType.GetField("room", fields).SetValue(service, room);
                    return service;
                }
                var host = Service(true, resume.HostSeat.OperatorId);
                var guest = Service(false, memberId);
                void Connect(int id, string identity) => serviceType.GetMethod("AcceptVerifiedConnection", fields)
                    .Invoke(host, new object[] { id, identity, null });
                void Disconnect(int id) => serviceType.GetMethod("OnDisconnected", fields).Invoke(host, new object[] { id });
                void ReceiveSnapshot() => serviceType.GetMethod("OnSnapshot", fields).Invoke(guest, new object[] { room.Clone() });
                Connect(0, resume.HostSeat.OperatorId);
                Connect(2, "eos:original-2");
                int otherId = hostId == 1 ? 3 : 1;
                Connect(3, "eos:original-" + otherId);
                Assert.That(room.HostPlayerId, Is.EqualTo(hostId));
                Assert.That(room.Seats.Single(s => s.PlayerId == otherId).NetworkClientId, Is.EqualTo(3UL));
                var admission = new EosSeatAdmission();
                admission.Request();
                Assert.That(admission.Decide(EosSeatAdmission.Availability(room, memberId, _ => true)), Is.EqualTo(EosSeatSignal.Offer));
                admission.Claim();
                Assert.That(admission.Decide(EosSeatAdmission.Availability(room, memberId, _ => true)), Is.EqualTo(EosSeatSignal.Granted));
                Connect(7, memberId);
                ReceiveSnapshot();
                Assert.That(guest.GetCurrentRoom().LocalPlayerId, Is.Zero);
                Assert.That(room.WaitingMembers.Single().MemberId, Is.EqualTo(memberId));
                Assert.That(EosSeatAdmission.Availability(room, memberId, _ => true), Is.EqualTo(EosSeatSignal.Duplicate));
                Assert.Throws<InvalidOperationException>(() => host.AssignResumeSeat(memberId, 1));
                Assert.Throws<InvalidOperationException>(() => host.AssignResumeSeat(memberId, 2));
                Disconnect(7);
                Assert.That(room.WaitingMembers, Is.Empty);
                Disconnect(2);
                Assert.Throws<InvalidOperationException>(() => host.AssignResumeSeat(memberId, 2));
                Connect(8, memberId);
                Assert.Throws<InvalidOperationException>(() => guest.AssignResumeSeat(memberId, 2));
                host.AssignResumeSeat(memberId, 2);
                ReceiveSnapshot();
                Assert.That(guest.GetCurrentRoom().LocalPlayerId, Is.EqualTo(2));
                var slot = RoomConfigurationService.FindSlot(room, 2);
                Assert.That(slot.Occupant.OperatorId, Is.EqualTo(memberId));
                Assert.That(slot.Occupant.NetworkClientId, Is.EqualTo(8));
                Assert.That(slot.Occupant.SteamId, Is.EqualTo(resume.Seats.Single(s => s.PlayerId == 2).SteamId));
                Assert.That(slot.IsUserReady, Is.False);
                Assert.That(room.WaitingMembers, Is.Empty);
                var rules = new RoomConfigurationService(caps);
                foreach (var player in room.Seats.Where(s => s.PlayerId != room.HostPlayerId))
                {
                    var ready = new SetRoomReadyRequest { CommandId = "ready-" + player.PlayerId, RoomId = room.RoomId,
                        RequestingPlayerId = player.PlayerId, ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision, IsUserReady = true };
                    Assert.That(RoomConfigurationMessage.Create(ready, caps, room.Configuration).Execute(room, player.PlayerId, rules).Success, Is.True);
                }
                var start = new StartConfiguredGameRequest { CommandId = "start", RoomId = room.RoomId,
                    RequestingPlayerId = room.HostPlayerId, ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision };
                Assert.That(rules.TryFreezeForLaunch(room, start, out _, out var reason), Is.True, reason);
                Assert.That(room.GameId, Is.EqualTo(save.GameId));
                Assert.That(room.LaunchPlayerOrder, Is.EqualTo(resume.LaunchPlayerOrder));
                Assert.That(EosSeatAdmission.Availability(room, "eos:original-2", _ => true), Is.EqualTo(EosSeatSignal.Started));
                Assert.That(RoomReadinessPolicy.TryResolveExpectedBinding(room.Seats, 8, slot.Occupant.SteamId, out var playerId), Is.True);
                Assert.That(playerId, Is.EqualTo(2));
                Disconnect(8);
                Assert.That(EosSeatAdmission.Availability(room, memberId, _ => true), Is.EqualTo(EosSeatSignal.Granted));
                Connect(9, memberId);
                Assert.That(RoomReadinessPolicy.TryResolveExpectedBinding(room.Seats, 9, slot.Occupant.SteamId, out playerId), Is.True);
                Assert.That(playerId, Is.EqualTo(2));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }
#endif
        [Test]
        public void ResumeRoomLocksConfigurationAndPreservesStartFactsAndPrivateBoundary()
        {
            var save = Save(1); var resume = ResumeRoomOptions.FromSave(save).ForHost(s => s.SteamId == 103);
            var room = new RoomState { RoomId = "saved-room" };
            var caps = new Capabilities(save.ContentHash);
            resume.ApplyTo(room, new PlayerSeat { PlayerId = 3, SteamId = 103, PlayerName = "房主", LobbyMemberPresent = true,
                TransportConnected = true, IdentityVerified = true, IsReady = true }, caps);
            var policy = new RoomConfigurationService(caps);
            Assert.That(policy.TryValidateLaunch(room, out _), Is.False);
            var change = policy.ChangeConfiguration(room, new ChangeRoomConfigurationRequest { CommandId = "change", RoomId = room.RoomId,
                RequestingPlayerId = 3, ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision, MapId = room.Configuration.MapId });
            Assert.That(change.Success, Is.False); Assert.That(change.ReasonCode, Is.EqualTo("resume_configuration_locked"));
            StartResumeRoom(room, policy);
            Assert.That(room.GameId, Is.EqualTo(save.GameId));
            Assert.That(room.LaunchPlayerOrder, Is.EqualTo(save.LaunchPlayerOrder));
            var restored = RestoreStartedHost(room, save, out _);
            Assert.That(restored.View.ViewerPlayerId, Is.EqualTo(3));
            Assert.That(RuleStateDigestService.Compute(restored.State),
                Is.EqualTo(save.ReadRecoveryBaseline().RuleStateDigest));
            Assert.That(save.LocalPlayerId, Is.EqualTo(1));
            Assert.That(JsonConvert.SerializeObject(room.RandomRuntime), Is.EqualTo(JsonConvert.SerializeObject(save.RandomState)));
            var json = RoomStateSerializer.Serialize(room);
            Assert.That(json, Does.Not.Contain("ArchiveJson")); Assert.That(json, Does.Not.Contain("ContinuationJson"));
            Assert.That(json, Does.Not.Contain("SimulationCheckpointJson"));
            Assert.That(json, Does.Not.Contain("SimulationBaselineJson"));
            Assert.That(RoomStateSerializer.TryDeserialize(json, out _, out _), Is.True);
            var broken = JObject.Parse(json); broken.Remove("Resume");
            Assert.That(RoomStateSerializer.TryDeserialize(broken.ToString(), out _, out _), Is.False);
        }
        internal static void StartResumeRoom(RoomState room, RoomConfigurationService policy)
        {
            foreach (var slot in room.SeatSlots.Where(s => s.Occupant != null))
            {
                var seat = slot.Occupant;
                seat.LobbyMemberPresent = seat.TransportConnected = seat.IdentityVerified = seat.IsReady = true;
                seat.NetworkClientId = seat.PlayerId == room.HostPlayerId ? 0 : (ulong)seat.PlayerId;
                slot.IsUserReady = true;
                slot.ReadyConfigurationRevision = room.Configuration.ConfigurationRevision;
            }
            var start = new StartConfiguredGameRequest { CommandId = "resume-start", RoomId = room.RoomId,
                RequestingPlayerId = room.HostPlayerId, ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision };
            Assert.That(policy.TryFreezeForLaunch(room, start, out _, out var reason), Is.True, reason);
        }
        internal static GameSession RestoreStartedHost(RoomState room, MatchSaveData save, out EffectRegistry registry)
        {
            var type = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp", true);
            var bootstrap = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
            var root = new UnityEngine.GameObject("续局建房席位夹具");
            root.SetActive(false);
            try
            {
                var context = root.AddComponent(type);
                type.GetMethod("ConfigureSavedRoom").Invoke(context, new object[] { LaunchMode.Host, room.HostPlayerId, room, save });
                var result = bootstrap.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                    .Invoke(null, new object[] { context, false, false });
                Assert.That(result.GetType().GetField("LocalPlayerId").GetValue(result), Is.EqualTo(room.HostPlayerId));
                registry = (EffectRegistry)result.GetType().GetField("EffectRegistry").GetValue(result);
                return (GameSession)result.GetType().GetField("Session").GetValue(result);
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }
        [Test]
        public void OldOrMixedSaveIsRejectedBeforeRestoringState()
        {
            var save = Save(); save.Version = 1; Assert.Throws<InvalidOperationException>(save.Validate);
            save.Version = 2; Assert.Throws<InvalidOperationException>(save.Validate);
            save.Version = 3; Assert.Throws<InvalidOperationException>(save.Validate);
            save.Version = MatchSaveData.CurrentVersion; save.Seats[0].Color = save.Seats[1].Color; Assert.Throws<InvalidOperationException>(save.Validate);
            save = Save(); var baselineJson = JObject.Parse(save.SimulationBaselineJson); baselineJson["ContentPackHash"] = "混合保存点";
            save.SimulationBaselineJson = baselineJson.ToString(); Assert.Throws<InvalidOperationException>(save.Validate);
        }
        private sealed class ValidationTrace : IMatchSaveTrace
        {
            public int Reused;
            public void SetSourceRevision(int revision) { }
            public void Point(string stage) { if (stage == "save.validate.reused") Reused++; }
            public IDisposable Begin(string stage) => null;
        }
        [Test]
        public void LoadValidationReusesOnlyTheSameUnchangedValidatedSave()
        {
            var save = Save(); var trace = new ValidationTrace();
            using var scope = new MatchSaveData.ValidationScope(true, trace);
            scope.Validate(save); scope.Validate(save);
            Assert.That(trace.Reused, Is.EqualTo(1));
            var oldVersion = save.Version; var oldRound = save.Round; var oldGame = save.GameId;
            var oldArchive = save.ArchiveJson; var oldContinuation = save.ContinuationJson; var oldBaseline = save.SimulationBaselineJson;
            var oldSteam = save.Seats[0].SteamId; var oldColor = save.Seats[0].Color; var oldName = save.Seats[0].PlayerName;
            void Invalid(Action change, Action undo)
            {
                scope.Validate(save); int before = trace.Reused;
                change(); Assert.Catch(() => scope.Validate(save)); Assert.That(trace.Reused, Is.EqualTo(before));
                undo(); scope.Validate(save);
            }
            Invalid(() => save.Version = 1, () => save.Version = oldVersion);
            Invalid(() => save.Round = oldRound + 1, () => save.Round = oldRound);
            Invalid(() => save.GameId = "changed", () => save.GameId = oldGame);
            Invalid(() => save.ArchiveJson = "{}", () => save.ArchiveJson = oldArchive);
            Invalid(() => save.ContinuationJson = "{}", () => save.ContinuationJson = oldContinuation);
            Invalid(() => save.SimulationBaselineJson = "{}", () => save.SimulationBaselineJson = oldBaseline);
            Invalid(() => save.Seats[0].SteamId = 0, () => save.Seats[0].SteamId = oldSteam);
            Invalid(() => save.Seats[0].Color = save.Seats[1].Color, () => save.Seats[0].Color = oldColor);
            int beforeName = trace.Reused; save.Seats[0].PlayerName = oldName + "新"; scope.Validate(save);
            Assert.That(trace.Reused, Is.EqualTo(beforeName));
            var first = scope.ReadRecoveryBaseline(save); first.GameId = "mutated-copy";
            Assert.That(scope.ReadRecoveryBaseline(save).GameId, Is.EqualTo(save.GameId));
            var changed = ResumeRoomOptions.FromSaveWithValidation(save, scope);
            Assert.That(changed.Seats[0].PlayerName, Is.EqualTo(oldName + "新"));
        }
        [Test]
        public void LoadValidationDoesNotReuseAnotherSaveOrAChangedJsonReference()
        {
            var save = Save(); var trace = new ValidationTrace();
            using var scope = new MatchSaveData.ValidationScope(true, trace);
            scope.Validate(save); int before = trace.Reused;
            save.ArchiveJson = new string(save.ArchiveJson.ToCharArray()); scope.Validate(save);
            Assert.That(trace.Reused, Is.EqualTo(before));
            var copy = (MatchSaveData)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(save, null);
            scope.Validate(copy); Assert.That(trace.Reused, Is.EqualTo(before));
            scope.Validate(copy); Assert.That(trace.Reused, Is.EqualTo(before + 1));
        }
        [Test]
        public void ExplicitlySuppliedIsolatedHostSaveCanRecoverAndAnswerItsPendingRequest()
        {
            const string prefix = "--yc-isolated-host-save=";
            string requested = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal));
            if (requested == null) Assert.Ignore("仅显式提供 TestResults 内的存档副本时运行。");
            string root = Path.GetFullPath(requested.Substring(prefix.Length));
            string allowed = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "TestResults")) + Path.DirectorySeparatorChar;
            Assert.That(root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase), Is.True);
            var storeType = Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
            var store = Activator.CreateInstance(storeType, root);
            using var validation = new MatchSaveData.ValidationScope(reuseUnchangedValidation: true);
            var save = (MatchSaveData)storeType.GetMethod("ReadWithValidation").Invoke(store, new object[] { 4, validation });
            string core = Path.Combine(Directory.GetCurrentDirectory(), "Builds/SaveRecoveryDistributionR1-20261114/tuohuang_Data/StreamingAssets/Content/core");
            var runtime = Type.GetType("YC.Presentation.ExternalContentRuntime, Assembly-CSharp", true);
            runtime.GetMethod("ConfigureRegistered", BindingFlags.Public | BindingFlags.Static).Invoke(null, new object[] { core, Path.Combine(root, "隔离表现目录") });
            var bootstrapper = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
            object result = null;
            try { result = bootstrapper.GetMethod("RestoreWithValidation").Invoke(null, new object[] { null, save, validation }); }
            catch (TargetInvocationException error) { Assert.Fail(error.InnerException?.ToString() ?? error.ToString()); }
            var session = (GameSession)result.GetType().GetField("Session").GetValue(result);
            Assert.That(session.State.Round, Is.EqualTo(7));
            Assert.That(validation.ReadRecoveryBaseline(save).ConfirmedCommands.Count, Is.EqualTo(696));
            var card = session.State.ItemZones.Items.Single(i => i.DefinitionId == "entrepreneur.ability.T09" && i.OwnerSubject.PlayerId == 3);
            var zone = session.State.ItemZones.Zones.Single(z => z.ParentId == card.ItemId && z.LocalZoneId == "markers");
            Assert.That(session.State.ItemZones.Items.Count(i => i.ZoneId == zone.ZoneId && i.TypeId == "core.player_marker" && i.OwnerSubject.PlayerId == 3), Is.EqualTo(2));
            var request = session.State.EffectRuntime.InteractionRequests.Single(r => r.Status == "open" && r.AnsweringPlayerId == 3);
            Assert.That(session.ProjectFor(GameStateViewer.Player(3)).Interactions.Any(q => q.InteractionId == request.GetStableInteractionId()), Is.True);
            int revision = session.State.EffectRuntime.StateRevision;
            var answer = DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(session, 3, "isolated-host-save-answer");
            var applied = session.Submit(answer);
            Assert.That(applied.Succeeded, Is.True, applied.LogMessage);
            Assert.That(session.State.EffectRuntime.StateRevision, Is.GreaterThan(revision));
            Assert.That(session.State.EffectRuntime.LastFaultCode, Is.Empty);
        }
        [Test]
        public void StoreRoundTripsFullCheckpointAndDetectsCorruption()
        {
            var save = Save();
            var path = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "SaveResume-StoreTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            try
            {
                var storeType = Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
                var store = Activator.CreateInstance(storeType, path);
                ((Task)storeType.GetMethod("SaveAsync").Invoke(store, new object[] { save, 0 })).GetAwaiter().GetResult();
                var actual = (MatchSaveData)storeType.GetMethod("Read").Invoke(store, new object[] { 0 });
                Assert.That(actual.SimulationCheckpointJson, Is.Null);
                Assert.That(actual.SimulationBaselineJson, Is.EqualTo(save.SimulationBaselineJson));
                Assert.That(actual.GetOrBuildSimulationCheckpointJson(), Is.EqualTo(save.GetOrBuildSimulationCheckpointJson()));
                Assert.That(RuleStateDigestService.Compute(Restore(actual).State), Is.EqualTo(RuleStateDigestService.Compute(Restore(save).State)));
                var metaFile = Path.Combine(path, "manual-1.meta.json");
                var payloadFile = Path.Combine(path, "manual-1.save.gz");
                Assert.That(File.Exists(metaFile) && File.Exists(payloadFile), Is.True);
                var text = File.ReadAllText(metaFile);
                File.WriteAllText(metaFile, text.Replace(save.GameId, "invalid-match"));
                Assert.Throws<TargetInvocationException>(() => storeType.GetMethod("Read").Invoke(store, new object[] { 0 }));
                ((Task)storeType.GetMethod("DeleteByIdAsync").Invoke(store, new object[] { "manual-1" })).GetAwaiter().GetResult();
                Assert.That(File.Exists(metaFile) || File.Exists(payloadFile), Is.False);
            }
            finally
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
        }

        [Test]
        public void StorePurgesLegacyAndOutdatedSavesWhileKeepingValidCrossConfigurationSaves()
        {
            var save = Save();
            var root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "SaveResume-PurgeTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var storeType = Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
                var store = Activator.CreateInstance(storeType, root);
                ((Task)storeType.GetMethod("SaveManualAsync").Invoke(store, new object[] { save, "manual-keep-valid" })).GetAwaiter().GetResult();

                File.WriteAllText(Path.Combine(root, "manual-1.json"), "{\"Format\":\"YC.MatchSave\",\"Version\":3}");
                File.WriteAllText(Path.Combine(root, "auto-2.json.bak"), "legacy-bak");
                File.Copy(Path.Combine(root, "manual-keep-valid.meta.json"), Path.Combine(root, "manual-old-ver.meta.json"));
                File.Copy(Path.Combine(root, "manual-keep-valid.save.gz"), Path.Combine(root, "manual-old-ver.save.gz"));
                var oldVerMeta = JObject.Parse(File.ReadAllText(Path.Combine(root, "manual-old-ver.meta.json")));
                oldVerMeta["SaveId"] = "manual-old-ver";
                oldVerMeta["Version"] = 3;
                File.WriteAllText(Path.Combine(root, "manual-old-ver.meta.json"), oldVerMeta.ToString(Formatting.None));

                File.Copy(Path.Combine(root, "manual-keep-valid.meta.json"), Path.Combine(root, "manual-stale-hash.meta.json"));
                File.Copy(Path.Combine(root, "manual-keep-valid.save.gz"), Path.Combine(root, "manual-stale-hash.save.gz"));
                var staleMeta = JObject.Parse(File.ReadAllText(Path.Combine(root, "manual-stale-hash.meta.json")));
                staleMeta["SaveId"] = "manual-stale-hash";
                staleMeta["ContentHash"] = "outdated-content-hash";
                File.WriteAllText(Path.Combine(root, "manual-stale-hash.meta.json"), staleMeta.ToString(Formatting.None));

                Func<GameRuleConfiguration, string> resolver = _ => save.ContentHash;
                storeType.GetMethod("PurgeOutdatedSaves").Invoke(store, new object[] { resolver });

                Assert.That(File.Exists(Path.Combine(root, "manual-1.json")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "auto-2.json.bak")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "manual-old-ver.meta.json")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "manual-old-ver.save.gz")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "manual-stale-hash.meta.json")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "manual-stale-hash.save.gz")), Is.False);
                Assert.That(File.Exists(Path.Combine(root, "manual-keep-valid.meta.json")), Is.True);
                Assert.That(File.Exists(Path.Combine(root, "manual-keep-valid.save.gz")), Is.True);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void ManualSavesAllowMultiplePerGameAndAutomaticSlotsRollOverWithoutBlockingLoad()
        {
            var root = Path.Combine(Directory.GetCurrentDirectory(), "TestResults", "SaveResume-SlotModel", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var storeType = Type.GetType("YC.Infrastructure.Persistence.MatchSaveStore, Assembly-CSharp", true);
                var store = Activator.CreateInstance(storeType, root);
                var baseSave = Save();
                var saveManual = storeType.GetMethod("SaveManualAsync");
                var saveAsync = storeType.GetMethod("SaveAsync");

                for (int i = 0; i < 4; i++)
                {
                    baseSave.SavedUtcTicks = DateTime.UtcNow.AddMinutes(i).Ticks;
                    ((Task)saveManual.Invoke(store, new object[] { baseSave, null })).GetAwaiter().GetResult();
                }

                for (int g = 1; g <= 7; g++)
                {
                    var other = CloneSaveWithGameId(baseSave, "auto-game-" + g, DateTime.UtcNow.AddHours(g).Ticks);
                    ((Task)saveAsync.Invoke(store, new object[] { other, -1 })).GetAwaiter().GetResult();
                }

                var previews = ((System.Collections.IEnumerable)storeType.GetMethod("ListPreviews").Invoke(store, null)).Cast<object>().ToList();
                var slotType = previews[0].GetType();
                bool IsAuto(object s) => (bool)slotType.GetField("IsAutomatic").GetValue(s);
                bool IsLatest(object s) => (bool)slotType.GetField("IsLatest").GetValue(s);
                string SaveId(object s) => (string)slotType.GetField("SaveId").GetValue(s);
                MatchSaveData Data(object s) => (MatchSaveData)slotType.GetField("Data").GetValue(s);

                var autos = previews.Where(IsAuto).ToList();
                var manuals = previews.Where(s => !IsAuto(s)).ToList();
                int autoCount = (int)storeType.GetField("AutomaticSlotCount").GetValue(null);
                Assert.That(autos.Count, Is.EqualTo(autoCount));
                Assert.That(autos.Count(IsLatest), Is.EqualTo(1));
                Assert.That(Data(autos.First(IsLatest)).GameId, Is.EqualTo("auto-game-7"));
                Assert.That(autos.Select(s => Data(s).GameId), Is.EquivalentTo(new[] { "auto-game-3", "auto-game-4", "auto-game-5", "auto-game-6", "auto-game-7" }));
                Assert.That(manuals.Count, Is.EqualTo(4));
                Assert.That(manuals.All(m => Data(m).GameId == baseSave.GameId), Is.True);

                var readById = storeType.GetMethod("ReadForResumeById");
                foreach (var manual in manuals)
                {
                    var args = new object[] { SaveId(manual), null, null };
                    var loaded = (MatchSaveData)readById.Invoke(store, args);
                    Assert.That(loaded.GameId, Is.EqualTo(baseSave.GameId));
                }
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        private static MatchSaveData CloneSaveWithGameId(MatchSaveData source, string newGameId, long savedUtcTicks)
        {
            var archive = JObject.Parse(source.ArchiveJson);
            var state = archive["Snapshot"]["State"];
            state["GameId"] = newGameId;
            var random = state["RandomRuntime"].ToObject<GameplayRandomState>();
            random.GameId = newGameId;
            state["RandomRuntime"] = JToken.FromObject(random);

            var copy = source.CreateDetachedCopy();
            copy.Mode = LaunchMode.Local;
            copy.GameId = newGameId;
            copy.SavedUtcTicks = savedUtcTicks;
            copy.Preview.RandomRuntime = random;
            copy.ArchiveJson = archive.ToString(Formatting.None);
            copy.SimulationBaselineJson = null;
            copy.SimulationCheckpointJson = null;
            copy.Validate();
            return copy;
        }
        internal sealed class Capabilities : IRoomContentCapabilityProvider
        {
            private readonly string hash;
            public Capabilities(string value) { hash = value; }
            public string GetContentPackHash(GameRuleConfiguration configuration) => hash;
            public bool TryValidate(GameRuleConfiguration configuration, out string reason) { reason = ""; return true; }
        }
    }
}
