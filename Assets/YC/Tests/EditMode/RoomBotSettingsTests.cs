using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using YC.AI.Valuation;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class RoomBotSettingsTests
    {
        private sealed class TestContentProvider : IRoomContentCapabilityProvider
        {
            public string GetContentPackHash(GameRuleConfiguration configuration)
            {
                if (configuration == null || !configuration.TryValidate(out _)) return string.Empty;
                var suffix = configuration.RuleModeId == "standard" ? "" : ":" + configuration.RuleModeId;
                return "bot-test-content:" + configuration.PlayerCount + ":" + configuration.MapId + ":" +
                    string.Join(",", configuration.EnabledExpansionIds) + suffix;
            }

            public bool TryValidate(GameRuleConfiguration configuration, out string reasonCode)
            {
                if (configuration != null) return configuration.TryValidate(out reasonCode);
                reasonCode = "content_not_ready";
                return false;
            }
        }

        private sealed class FakeOnlineNetwork : IOnlineRoomService, IPreconfiguredRoomHost, IRoomBotControl
        {
            private readonly IRoomContentCapabilityProvider content;
            private readonly RoomConfigurationService authority;
            private RoomState room;

            public FakeOnlineNetwork(IRoomContentCapabilityProvider content)
            {
                this.content = content;
                authority = new RoomConfigurationService(content, localPlayers: false);
            }

            public bool SupportsFriendInvites => false;
            public bool HasPendingLobbyJoinRequest => false;
            public bool SupportsBots => true;

            public event Action<RoomState> RoomUpdated;
            public event Action<RoomState> GameStarted { add { } remove { } }
            public event Action RoomDisbanded { add { } remove { } }
            public event Action<string> ErrorOccurred { add { } remove { } }
            public event Action<string> LobbyJoinRequested { add { } remove { } }

            public void Initialize() { }
            public void Shutdown() { }
            public RoomState GetCurrentRoom() => room?.Clone();
            public void InviteFriends() { }
            public bool TryConsumePendingLobbyJoinRequest(out string lobbyId) { lobbyId = string.Empty; return false; }
            public Task<RoomState> CreateRoomAsync(string hostPlayerName, int playerCount) => throw new NotSupportedException();
            public Task<RoomState> JoinRoomAsync(string roomId, string playerName) => throw new NotSupportedException();
            public Task StartGameAsync() => throw new NotSupportedException();

            public System.Threading.Tasks.Task<RoomState> CreateRoomFromSnapshotAsync(RoomState localRoom)
            {
                var hostSeat = RoomConfigurationService.FindSlot(localRoom, localRoom.HostPlayerId).Occupant.Clone();
                hostSeat.SteamId = 76561198000000001UL;
                hostSeat.TransportConnected = true;
                hostSeat.IdentityVerified = true;
                hostSeat.IsReady = true;
                room = RoomHostSnapshot.Create(localRoom, "fake-online-room", hostSeat, content);
                RoomUpdated?.Invoke(room.Clone());
                return System.Threading.Tasks.Task.FromResult(room.Clone());
            }

            public System.Threading.Tasks.Task<RoomConfigurationResult> ChangeConfigurationAsync(ChangeRoomConfigurationRequest r) => Exec(authority.ChangeConfiguration(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> SetReadyAsync(SetRoomReadyRequest r) => Exec(authority.SetReady(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> SetSeatStatusAsync(SetRoomSeatStatusRequest r) => Exec(authority.SetSeatStatus(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> RequestSeatSwapAsync(RequestRoomSeatSwapRequest r) => Exec(authority.RequestSeatSwap(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> ConfirmSeatSwapAsync(ConfirmRoomSeatSwapRequest r) => Exec(authority.ConfirmSeatSwap(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> AddBotPlayerAsync(AddBotRoomPlayerRequest r) => Exec(authority.AddBotPlayer(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> RemoveBotPlayerAsync(RemoveBotRoomPlayerRequest r) => Exec(authority.RemoveBotPlayer(room, r));
            public System.Threading.Tasks.Task<RoomConfigurationResult> UpdateBotPlayerAsync(UpdateBotRoomPlayerRequest r) => Exec(authority.UpdateBotPlayer(room, r));

            public System.Threading.Tasks.Task<RoomConfigurationResult> StartConfiguredGameAsync(StartConfiguredGameRequest r)
            {
                authority.TryFreezeForLaunch(room, r, out _, out var reason);
                return Exec(RoomConfigurationService.Result(room, reason));
            }

            private System.Threading.Tasks.Task<RoomConfigurationResult> Exec(RoomConfigurationResult result)
            {
                if (result.Success && result.Snapshot != null) RoomUpdated?.Invoke(result.Snapshot.Clone());
                return System.Threading.Tasks.Task.FromResult(result);
            }

            public void Dispose() { }
        }

        private static T MakeRequest<T>(RoomState room, int requesterId = -1) where T : RoomConfigurationRequest, new()
        {
            return new T
            {
                CommandId = Guid.NewGuid().ToString("N"),
                RoomId = room.RoomId,
                RequestingPlayerId = requesterId > 0 ? requesterId : room.LocalPlayerId,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision
            };
        }

        private static RoomState CreateOnlineRoom(IRoomContentCapabilityProvider content)
        {
            var room = new RoomState
            {
                RoomId = "online-room-1",
                HostPlayerId = 1,
                LocalPlayerId = 1,
                Configuration = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    RuleModeId = "standard",
                    EnabledExpansionIds = new List<string> { "core" },
                    PlayerCount = 2
                }
            };
            room.Configuration.ContentPackHash = content.GetContentPackHash(room.Configuration);
            room.SeatSlots[0].Status = "occupied";
            room.SeatSlots[0].Occupant = new PlayerSeat
            {
                PlayerId = 1,
                SteamId = 76561198000000001UL,
                OperatorId = "steam:76561198000000001",
                PlayerName = "房主",
                Color = PlayerColor.Green,
                LobbyMemberPresent = true,
                TransportConnected = true,
                IdentityVerified = true,
                NetworkClientId = 0UL,
                IsReady = true,
                ContentPackHash = room.Configuration.ContentPackHash,
                RuleContractVersion = room.Configuration.RuleContractVersion
            };
            room.SeatSlots[1].Status = "open";
            room.SeatSlots[2].Status = "open";
            room.SeatSlots[3].Status = "open";
            room.Configuration.PlayerCount = 1;
            room.Configuration.ContentPackHash = content.GetContentPackHash(room.Configuration);
            room.SeatSlots[0].Occupant.ContentPackHash = room.Configuration.ContentPackHash;
            return room;
        }

        [Test]
        public void BotProfileCatalog_NormalizesAndRejectsInternalTermsOrOutOfRangeValues()
        {
            Assert.That(BotSeatProfileCatalog.DifficultyOptions.Count, Is.GreaterThanOrEqualTo(3));
            Assert.That(
                BotSeatProfileCatalog.AdvancedEffectOptions.Select(o => o.Key).ToArray(),
                Is.EqualTo(new[] { "influence.place", "influence.remove", "influence.move", "influence.replace" }));
            foreach (var route in BotSeatProfileCatalog.RouteStyleOptions)
            {
                Assert.That(route.DisplayName, Does.Not.Contain("蹲坑"));
                Assert.That(route.DisplayName, Does.Not.Contain("红区"));
                Assert.That(route.Description, Does.Not.Contain("蹲坑"));
                Assert.That(route.Description, Does.Not.Contain("红区"));
            }
            foreach (var relOpt in BotSeatProfileCatalog.RelationStyleOptions)
            {
                Assert.That(relOpt.DisplayName, Does.Not.Contain("蹲坑"));
                Assert.That(relOpt.DisplayName, Does.Not.Contain("红区"));
                Assert.That(relOpt.Description, Does.Not.Contain("蹲坑"));
                Assert.That(relOpt.Description, Does.Not.Contain("红区"));
            }

            var raw = new BotSeatProfile
            {
                DifficultyId = "hard",
                RouteStyleId = "camp",
                RelationStyleId = "vindictive",
                DisplayName = "  铁面军师  ",
                EffectValueOverrides = new Dictionary<string, double>
                {
                    ["influence.remove"] = 9.0, // 默认值应自动折叠剔除
                    ["influence.place"] = 14.5
                }
            };

            Assert.That(BotSeatProfileCatalog.TryNormalize(raw, 1, out var normalized, out var err), Is.True, err);
            Assert.That(BotSeatProfileCatalog.RouteStyleSelectable, Is.False);
            Assert.That(BotSeatProfileCatalog.RelationStyleSelectable, Is.True);
            Assert.That(normalized.RouteStyleId, Is.EqualTo(BotSeatProfileCatalog.DefaultRouteStyleId));
            Assert.That(normalized.RelationStyleId, Is.EqualTo("vindictive"));
            Assert.That(normalized.DisplayName, Is.EqualTo("铁面军师"));
            Assert.That(normalized.EffectValueOverrides.ContainsKey("influence.remove"), Is.False);
            Assert.That(normalized.EffectValueOverrides["influence.place"], Is.EqualTo(14.5).Within(0.01));
            Assert.That(BotSeatProfileCatalog.FormatSummary(normalized), Does.Contain("困难").And.Contain("强压对抗").And.Contain("自定义1项"));

            var normalWithStyle = new BotSeatProfile
            {
                DifficultyId = "normal",
                RouteStyleId = "auto",
                RelationStyleId = "vindictive",
                DisplayName = "标准人机"
            };
            Assert.That(BotSeatProfileCatalog.TryNormalize(normalWithStyle, 2, out var normalizedNormal, out var normErr), Is.True, normErr);
            Assert.That(normalizedNormal.RelationStyleId, Is.EqualTo(BotSeatProfileCatalog.DefaultRelationStyleId));
            Assert.That(BotSeatProfileCatalog.FormatSummary(normalizedNormal), Does.Contain("标准").And.Not.Contain("强压对抗").And.Not.Contain("均衡稳健"));

            var outOfRange = raw.Clone();
            outOfRange.EffectValueOverrides["influence.place"] = -5.0;
            Assert.That(BotSeatProfileCatalog.TryNormalize(outOfRange, 1, out _, out _), Is.False);

            var disallowedKey = raw.Clone();
            disallowedKey.EffectValueOverrides["facility.build"] = 35.0;
            Assert.That(BotSeatProfileCatalog.TryNormalize(disallowedKey, 1, out _, out _), Is.False);
            Assert.That(BotSeatProfileCatalog.TryValidate(disallowedKey, out _), Is.False);

            var unknownKey = raw.Clone();
            unknownKey.EffectValueOverrides["unknown.effect"] = 12.0;
            Assert.That(BotSeatProfileCatalog.TryNormalize(unknownKey, 1, out _, out _), Is.False);
        }

        [Test]
        public void RoomConfigurationService_SupportsAddUpdateSwapRemoveBotInLocalAndOnlineRooms()
        {
            var content = new TestContentProvider();
            var service = new RoomConfigurationService(content, localPlayers: false);
            var room = CreateOnlineRoom(content);

            var addReq = MakeRequest<AddBotRoomPlayerRequest>(room);
            addReq.SeatIndex = 1;
            addReq.BotProfile = new BotSeatProfile
            {
                DifficultyId = "easy",
                RouteStyleId = "redzone",
                RelationStyleId = "neutral",
                DisplayName = "先锋人机",
                EffectValueOverrides = new Dictionary<string, double> { ["influence.replace"] = 21.0 }
            };

            var addResult = service.AddBotPlayer(room, addReq);
            Assert.That(addResult.Success, Is.True, addResult.ReasonCode);
            Assert.That(room.PlayerCount, Is.EqualTo(2));
            Assert.That(room.SeatSlots[1].Occupant.IsBot, Is.True);
            Assert.That(room.SeatSlots[1].IsUserReady, Is.True);
            Assert.That(room.SeatSlots[1].Occupant.SteamId, Is.Zero);
            Assert.That(RoomStateSerializer.TryValidate(room, out var validateReason), Is.True, validateReason);

            var serialized = RoomStateSerializer.Serialize(room);
            Assert.That(RoomStateSerializer.TryDeserialize(serialized, out var roundTripped, out var rtReason), Is.True, rtReason);
            Assert.That(roundTripped.SeatSlots[1].Occupant.IsBot, Is.True);
            Assert.That(roundTripped.SeatSlots[1].Occupant.BotProfile.EffectValueOverrides["influence.replace"], Is.EqualTo(21.0).Within(0.01));

            // 配置变更后人机自动更新哈希并保持就绪
            var cfgReq = MakeRequest<ChangeRoomConfigurationRequest>(room);
            cfgReq.MapId = StaticMapDefinitions.ThreePlayerMapId;
            cfgReq.RuleModeId = "standard";
            cfgReq.EnabledExpansionIds = new List<string> { "core", "enterprise" };
            Assert.That(service.ChangeConfiguration(room, cfgReq).Success, Is.True);
            Assert.That(room.SeatSlots[1].IsUserReady, Is.True);
            Assert.That(room.SeatSlots[1].ReadyConfigurationRevision, Is.EqualTo(room.Configuration.ConfigurationRevision));

            // 联机房间也允许开局（1 房主 + 1 人机）
            Assert.That(service.TryValidateLaunch(room, out var launchReason), Is.True, launchReason);
            Assert.That(RoomReadinessPolicy.TryValidateStart(room, out var readinessReason), Is.True, readinessReason);

            // 更新人机参数
            var updReq = MakeRequest<UpdateBotRoomPlayerRequest>(room);
            updReq.SeatIndex = 1;
            updReq.BotProfile = new BotSeatProfile { DifficultyId = "hard", RouteStyleId = "camp", RelationStyleId = "balanced", DisplayName = "重装人机" };
            Assert.That(service.UpdateBotPlayer(room, updReq).Success, Is.True);
            Assert.That(room.SeatSlots[1].Occupant.PlayerName, Is.EqualTo("重装人机"));

            // 房主直接与人机换位
            var swapReq = MakeRequest<RequestRoomSeatSwapRequest>(room);
            swapReq.TargetSeatIndex = 1;
            Assert.That(service.RequestSeatSwap(room, swapReq).Success, Is.True);
            Assert.That(room.SeatSlots[1].Occupant.PlayerId, Is.EqualTo(1));
            Assert.That(room.SeatSlots[0].Occupant.IsBot, Is.True);

            // 房主移除人机
            var remReq = MakeRequest<RemoveBotRoomPlayerRequest>(room);
            remReq.SeatIndex = 0;
            Assert.That(service.RemoveBotPlayer(room, remReq).Success, Is.True);
            Assert.That(room.SeatSlots[0].Occupant, Is.Null);
            Assert.That(room.PlayerCount, Is.EqualTo(1));
        }

        [Test]
        public void RoomSessionService_PreservesBotsWhenTogglingOnline_AndBlocksHotseatHumans()
        {
            var content = new TestContentProvider();
            using var session = new RoomSessionService(content, () => new FakeOnlineNetwork(content));
            session.Initialize();
            var local = session.CreateRoomAsync("房主", 4).GetAwaiter().GetResult();

            var addBot = MakeRequest<AddBotRoomPlayerRequest>(local);
            addBot.SeatIndex = 1;
            addBot.BotProfile = BotSeatProfileCatalog.CreateDefault(1);
            Assert.That(session.AddBotPlayerAsync(addBot).GetAwaiter().GetResult().Success, Is.True);

            // 仅 1 房主 + 1 人机时可正常切换联机并保留人机
            var online = session.SetOnlineAsync(true).GetAwaiter().GetResult();
            Assert.That(session.IsOnline, Is.True);
            Assert.That(online.PlayerCount, Is.EqualTo(2));
            Assert.That(online.SeatSlots[1].Occupant.IsBot, Is.True);

            // 切回本地仍保留人机
            var offline = session.SetOnlineAsync(false).GetAwaiter().GetResult();
            Assert.That(session.IsOnline, Is.False);
            Assert.That(offline.PlayerCount, Is.EqualTo(2));
            Assert.That(offline.SeatSlots[1].Occupant.IsBot, Is.True);

            // 再加本地热座真人后必须禁止直接切联机
            var addLocal = MakeRequest<AddLocalRoomPlayerRequest>(offline);
            addLocal.SeatIndex = 2;
            addLocal.PlayerName = "热座玩家";
            Assert.That(session.AddLocalPlayerAsync(addLocal).GetAwaiter().GetResult().Success, Is.True);
            Assert.Throws<InvalidOperationException>(() => session.SetOnlineAsync(true).GetAwaiter().GetResult());
        }

        [Test]
        public void MatchSaveDataAndResumeOptions_DistinguishHumanReplicasFromBots()
        {
            var baseline = new SimulationRecoveryBaselineDto
            {
                GameId = "game-1",
                ContentPackHash = "hash-1",
                SimulationEpoch = 2,
                MembershipVersion = 1,
                ConfirmedGlobalSequence = 0,
                CommandPrefixDigest = OperationCommandCanonicalizer.EmptyPrefixDigest,
                FrozenPlayerIds = new List<int> { 1, 2, 3 },
                RequiredReplicaIds = new List<string>
                {
                    DeterministicSimulationSessionOptions.ReplicaIdForPlayer(1),
                    DeterministicSimulationSessionOptions.ReplicaIdForPlayer(3)
                }
            };

            var hostOpts = MatchSaveData.OptionsFor(baseline, true, 1);
            Assert.That(hostOpts.FrozenPlayerIds, Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(hostOpts.RequiredReplicaIds, Is.EqualTo(new[] { "player.1", "player.3" }));
            Assert.That(hostOpts.BotPlayerIds, Is.EqualTo(new[] { 2 }));

            // 纯真人局 BotPlayerIds 必须为空，不回归原有存档协议
            var allHumanBaseline = new SimulationRecoveryBaselineDto
            {
                GameId = "game-2",
                ContentPackHash = "hash-1",
                SimulationEpoch = 2,
                MembershipVersion = 1,
                ConfirmedGlobalSequence = 0,
                CommandPrefixDigest = OperationCommandCanonicalizer.EmptyPrefixDigest,
                FrozenPlayerIds = new List<int> { 1, 2 },
                RequiredReplicaIds = new List<string> { "player.1", "player.2" }
            };
            var allHumanOpts = MatchSaveData.OptionsFor(allHumanBaseline, true, 1);
            Assert.That(allHumanOpts.BotPlayerIds, Is.Empty);
        }

        [Test]
        public void LocalPlayerResolver_SkipsBotSeatsInHotseatMode()
        {
            var resolver = new LocalPlayerResolver();
            var state = new GameState
            {
                Round = 1,
                Phase = GamePhase.ActionRound1,
                CurrentPlayerId = 2
            };
            state.Players.Add(new PlayerState { PlayerId = 1, Name = "Human" });
            state.Players.Add(new PlayerState { PlayerId = 2, Name = "Bot" });

            Assert.That(resolver.Resolve(state, 1, true, id => id == 2), Is.EqualTo(1));

            state.Phase = GamePhase.ResourceCollection;
            state.Players[0].HasCollectedResourcesThisRound = true;
            state.Players[1].HasCollectedResourcesThisRound = false;
            Assert.That(resolver.Resolve(state, 1, true, id => id == 2), Is.EqualTo(1));
        }

        [Test]
        public void DeterministicSimulationCoordinator_ExecutesHostBotCommandAndReplicatesToHumanClient()
        {
            var sessions = DeterministicSimulationCoordinatorTests.CreateFormalSessions(out var registries, uniqueSeatColors: true);
            var hostSession = sessions[0];
            var guestMirror = sessions[1];
            var installer = new InitialSimulationCheckpointInstaller(guestMirror, registries[1], GameStateViewer.Player(1));
            var archiveJson = HostRecoveryService.SerializeArchive(hostSession.CreateHostArchive());
            Assert.That(installer.TryInstall("bot-test.initial", archiveJson, out var installResult), Is.True, installResult.Diagnostic);
            var allPlayers = hostSession.State.Players.Select(p => p.PlayerId).OrderBy(id => id).ToArray();
            Assert.That(allPlayers, Is.EqualTo(new[] { 1, 2, 3 }));

            // 1 = 人类客机, 2 = Host托管人机, 3 = 人类房主（与 FormalFixture 一致）
            var hostOpts = DeterministicSimulationSessionOptions.CreateInitial(true, 3, hostSession, allPlayers, new[] { 2 });
            var guestOpts = DeterministicSimulationSessionOptions.CreateInitial(false, 1, guestMirror, allPlayers, new[] { 2 });
            Assert.That(hostOpts.RequiredReplicaIds, Is.EqualTo(new[] { "player.1", "player.3" }));
            Assert.That(hostOpts.BotPlayerIds, Is.EqualTo(new[] { 2 }));

            var hostCoord = new DeterministicSimulationCoordinator(hostSession, hostOpts);
            var peerCoord = new DeterministicSimulationCoordinator(guestMirror, guestOpts);
            var broadcast = new List<OrderedOperationCommandDto>();
            var permits = new List<SimulationWindowPermitDto>();
            hostCoord.OrderedCommandProduced += cmd => broadcast.Add(cmd);
            hostCoord.BoundaryProduced += b => peerCoord.ReceiveBoundary(b);
            hostCoord.WindowPermitProduced += p => permits.Add(p);

            hostCoord.Begin();
            peerCoord.Begin();
            peerCoord.WindowReadyProduced += ready => hostCoord.ReceiveWindowReady(1, ready);
            Assert.That(peerCoord.ReceiveBoundary(hostCoord.ReadBoundary(0)), Is.True);
            foreach (var permit in permits) peerCoord.ReceiveWindowPermit(permit);
            Assert.That(permits.Count, Is.GreaterThanOrEqualTo(1), "无需等待人机副本即可完成边界许可放行");
            permits.Clear();

            // 若当前先轮到真人玩家 1/3 入场，则推进至出现人机 2 的待答交互窗口
            for (var step = 0; step < 6; step++)
            {
                var open = hostSession.State.EffectRuntime?.InteractionRequests?.FirstOrDefault(r => r != null && r.Status == "open");
                if (open == null || open.AnsweringPlayerId == 2) break;
                var actor = open.AnsweringPlayerId;
                var cmd = DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(hostSession, actor, "human-step-" + step);
                var actorCoord = actor == 3 ? hostCoord : peerCoord;
                Assert.That(actorCoord.TryCreateLocalProposal(cmd, out var proposal, out _), Is.True);
                var admitted = hostCoord.AdmitProposal(actor, proposal);
                Assert.That(admitted.Status, Is.EqualTo(OperationAdmissionStatus.Accepted));
                hostCoord.Pump(8);
                foreach (var ordered in broadcast) peerCoord.ReceiveOrdered(ordered);
                broadcast.Clear();
                peerCoord.Pump(8);
                foreach (var permit in permits) peerCoord.ReceiveWindowPermit(permit);
                permits.Clear();
            }

            var queryCalled = false;
            var botSubmitted = false;
            Assert.That(hostCoord.TryQueryBotView(2, view =>
            {
                queryCalled = true;
                Assert.That(view, Is.Not.Null);
                var openReq = view.Interactions?.FirstOrDefault(r => r.Status == "open" && r.AnsweringPlayerId == 2);
                if (openReq != null && openReq.CandidateIds.Count > 0)
                {
                    var cmd = new GameCommand
                    {
                        Kind = GameCommandKind.AnswerInteraction,
                        CommandId = Guid.NewGuid().ToString("N"),
                        PlayerId = 2,
                        OptionIds = new List<string> { openReq.CandidateIds[0] }
                    };
                    cmd.Parameters["interactionId"] = openReq.InteractionId;
                    cmd.Parameters["expectedRevision"] = openReq.StateRevision.ToString();
                    Assert.That(hostCoord.TrySubmitBotCommand(cmd, out var res), Is.True, res?.Validation?.Reason);
                    botSubmitted = true;
                }
            }), Is.True);
            Assert.That(queryCalled, Is.True);
            Assert.That(botSubmitted, Is.True, "玩家 2 应在入场交互窗口内由 Host 成功提交命令");
            hostCoord.Pump(8);
            foreach (var ordered in broadcast) peerCoord.ReceiveOrdered(ordered);
            peerCoord.Pump(8);

            Assert.That(RuleStateDigestService.Compute(hostSession.State), Is.EqualTo(RuleStateDigestService.Compute(guestMirror.State)));
        }

        [Test]
        public void GameplayBotDriver_AppliesEffectOverrides_AndStepsLocalMatch()
        {
            var driverType = Type.GetType("YC.Presentation.GameplayBotDriver, Assembly-CSharp");
            Assert.That(driverType, Is.Not.Null);
            var applyMethod = driverType.GetMethod("ApplyEffectOverrides", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            Assert.That(applyMethod, Is.Not.Null);

            var profile = ValueProfileFactory.CreateDefault();
            applyMethod.Invoke(null, new object[]
            {
                profile,
                new Dictionary<string, double>
                {
                    ["influence.place"] = 18.5,
                    ["facility.build"] = 42.0
                }
            });
            Assert.That(profile.EffectReferenceValues["influence.place"].DefaultValue, Is.EqualTo(18.5).Within(0.01));
            Assert.That(profile.EffectReferenceValues["facility.build"].DefaultValue, Is.EqualTo(42.0).Within(0.01));
        }

        [Test]
        public void GameplayBotDriver_PreservesAutoDynamicRouteStanceForMultipleRoomBots()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var launchType = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp");
            var driverType = Type.GetType("YC.Presentation.GameplayBotDriver, Assembly-CSharp");
            Assert.That(launchType, Is.Not.Null);
            Assert.That(driverType, Is.Not.Null);

            var go = new UnityEngine.GameObject("RoomBotAutoRouteTestContext");
            try
            {
                var launch = go.AddComponent(launchType);
                launchType.GetField("Mode").SetValue(launch, LaunchMode.Local);
                launchType.GetField("GameId").SetValue(launch, "room-bot-auto-multi-test");
                var seats = new List<PlayerSeat>
                {
                    new PlayerSeat { PlayerId = 1, PlayerName = "人机1", IsBot = true, BotProfile = new BotSeatProfile { DifficultyId = "normal", RouteStyleId = "auto", RelationStyleId = "vindictive" } },
                    new PlayerSeat { PlayerId = 2, PlayerName = "人机2", IsBot = true, BotProfile = new BotSeatProfile { DifficultyId = "hard", RouteStyleId = "auto", RelationStyleId = "balanced" } },
                    new PlayerSeat { PlayerId = 3, PlayerName = "人机3", IsBot = true, BotProfile = new BotSeatProfile { DifficultyId = "hard", RouteStyleId = "auto", RelationStyleId = "vindictive" } },
                    new PlayerSeat { PlayerId = 4, PlayerName = "人机4", IsBot = true, BotProfile = new BotSeatProfile { DifficultyId = "hard", RouteStyleId = "camp", RelationStyleId = "neutral" } }
                };
                launchType.GetField("Players").SetValue(launch, seats);

                var ctor = driverType.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)[0];
                using var driver = (IDisposable)ctor.Invoke(new object[] { null, launch, mapQuery, null, null, null, null, 0.25f, null });
                var controller = (YC.AI.Coordination.BotMatchController)driverType.GetProperty("BotController").GetValue(driver);
                Assert.That(controller, Is.Not.Null);

                // 所有席位均保持 Auto 动态路线与 Balanced(1.0x 训练关系权重)，困难三档风格分别加载三套独立模型预设
                foreach (var pid in new[] { 1, 2, 3, 4 })
                {
                    Assert.That(controller.TryGetSeatConfiguration(pid, out var cfg), Is.True);
                    Assert.That(cfg.RouteStrategy, Is.EqualTo(YC.AI.Config.BotRouteStrategyId.Auto));
                    Assert.That(cfg.Style, Is.EqualTo(YC.AI.Config.BotRelationStyleId.Balanced));
                    var policy = controller.Coordinator.Seats[pid].Policy as YC.AI.Tactical.TacticalDecisionService;
                    Assert.That(policy, Is.Not.Null);
                    Assert.That(policy.Options.EnableDynamicRouteStance, Is.True);
                    Assert.That(policy.Options.FixedRouteStance, Is.EqualTo(YC.AI.Contracts.StrategicRouteStance.Undecided));
                    Assert.That(policy.Options.EnableRelationBonus, Is.True);
                    Assert.That(policy.Options.RelationLambda, Is.EqualTo(5.0).Within(1e-6));
                }

                Assert.That(controller.TryGetSeatConfiguration(1, out var cfg1) && !cfg1.UseHardPreset, Is.True);
                Assert.That(((YC.AI.Tactical.TacticalDecisionService)controller.Coordinator.Seats[2].Policy).ValueProfile.Profile.ProfileVersion,
                    Is.EqualTo(ValueProfileFactory.EnterpriseBalancedVersion));
                Assert.That(((YC.AI.Tactical.TacticalDecisionService)controller.Coordinator.Seats[3].Policy).ValueProfile.Profile.ProfileVersion,
                    Is.EqualTo(ValueProfileFactory.EnterpriseAggressiveVersion));
                Assert.That(((YC.AI.Tactical.TacticalDecisionService)controller.Coordinator.Seats[4].Policy).ValueProfile.Profile.ProfileVersion,
                    Is.EqualTo(ValueProfileFactory.EnterpriseFarmingVersion));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void EntrepreneurMode_AllowsPreservingAddingUpdatingAndLaunchingBots()
        {
            var content = new TestContentProvider();
            var service = new RoomConfigurationService(content, localPlayers: false);
            var room = CreateOnlineRoom(content);

            // 1. 标准模式下先添加 2 名人机
            for (int seatIndex = 1; seatIndex <= 2; seatIndex++)
            {
                var addBot = MakeRequest<AddBotRoomPlayerRequest>(room);
                addBot.SeatIndex = seatIndex;
                addBot.BotProfile = BotSeatProfileCatalog.CreateDefault(seatIndex);
                Assert.That(service.AddBotPlayer(room, addBot).Success, Is.True);
            }
            Assert.That(room.PlayerCount, Is.EqualTo(3));
            Assert.That(room.Seats.Count(s => s.IsBot), Is.EqualTo(2));

            // 2. 切换至企业家模式：保留全部人机座位并保持人数与哈希同步
            var switchToEntrepreneur = MakeRequest<ChangeRoomConfigurationRequest>(room);
            switchToEntrepreneur.MapId = StaticMapDefinitions.ThreePlayerMapId;
            switchToEntrepreneur.RuleModeId = "entrepreneur";
            switchToEntrepreneur.EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" };
            var switchResult = service.ChangeConfiguration(room, switchToEntrepreneur);
            Assert.That(switchResult.Success, Is.True, switchResult.ReasonCode);
            Assert.That(room.Configuration.RuleModeId, Is.EqualTo("entrepreneur"));
            Assert.That(service.AllowsBots(room.Configuration), Is.True);
            Assert.That(room.Seats.Count(s => s.IsBot), Is.EqualTo(2));
            Assert.That(room.PlayerCount, Is.EqualTo(3));

            // 3. 企业家模式下允许新增与编辑人机（4 人时自动切换到 4 人图）
            var addThirdBot = MakeRequest<AddBotRoomPlayerRequest>(room);
            addThirdBot.SeatIndex = 3;
            addThirdBot.BotProfile = BotSeatProfileCatalog.CreateDefault(3);
            var addResult = service.AddBotPlayer(room, addThirdBot);
            Assert.That(addResult.Success, Is.True, addResult.ReasonCode);
            Assert.That(room.PlayerCount, Is.EqualTo(4));
            Assert.That(room.Seats.Count(s => s.IsBot), Is.EqualTo(3));

            var updateBot = MakeRequest<UpdateBotRoomPlayerRequest>(room);
            updateBot.SeatIndex = 1;
            updateBot.BotProfile = new BotSeatProfile
            {
                DifficultyId = "hard",
                RouteStyleId = "camp",
                RelationStyleId = "balanced",
                DisplayName = "企业家测试人机"
            };
            var updateResult = service.UpdateBotPlayer(room, updateBot);
            Assert.That(updateResult.Success, Is.True, updateResult.ReasonCode);
            Assert.That(room.SeatSlots[1].Occupant.PlayerName, Is.EqualTo("企业家测试人机"));

            // 4. TryValidateLaunch 与 RoomReadinessPolicy.TryValidateStart 均允许企业家模式带人机开局
            Assert.That(service.TryValidateLaunch(room, out var launchReason), Is.True, launchReason);
            Assert.That(RoomReadinessPolicy.TryValidateStart(room, out var readinessReason), Is.True, readinessReason);

            // 5. GameplayBotDriver 在企业家模式下正常启用人机驱动
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var launchType = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp");
            var driverType = Type.GetType("YC.Presentation.GameplayBotDriver, Assembly-CSharp");
            var go = new UnityEngine.GameObject("EntrepreneurBotEnabledTest");
            try
            {
                var launch = go.AddComponent(launchType);
                launchType.GetField("Mode").SetValue(launch, LaunchMode.Local);
                launchType.GetField("GameId").SetValue(launch, "entrepreneur-with-bots");
                launchType.GetField("RuleConfiguration").SetValue(launch, room.Configuration.Clone());
                launchType.GetField("Players").SetValue(launch, room.Seats.Select(s => s.Clone()).ToList());
                var ctor = driverType.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)[0];
                using var driver = (IDisposable)ctor.Invoke(new object[] { null, launch, mapQuery, null, null, null, null, 0.25f, null });
                Assert.That((bool)driverType.GetProperty("IsEnabled").GetValue(driver), Is.True);
                Assert.That((int)driverType.GetProperty("BotCount").GetValue(driver), Is.EqualTo(3));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}
