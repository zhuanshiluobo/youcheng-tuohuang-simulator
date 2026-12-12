using System;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode
{
    // 联机进房链路优化：错误提示透传、等待房版本上报与房间号清洗。只覆盖纯 C# 规则，不启动 Steam/EOS。
    public sealed class OnlineJoinPathOptimizationTests
    {
        private const string Hash = "tested-basic-content";

        private sealed class BasicCapabilities : IRoomContentCapabilityProvider
        {
            public string GetContentPackHash(GameRuleConfiguration configuration) =>
                configuration.EnabledExpansionIds.Count == 1 && configuration.EnabledExpansionIds[0] == "core" ? Hash : string.Empty;
            public bool TryValidate(GameRuleConfiguration configuration, out string reasonCode)
            { reasonCode = GetContentPackHash(configuration).Length == 0 ? "content_not_ready" : string.Empty; return reasonCode.Length == 0; }
        }

        private readonly BasicCapabilities content = new BasicCapabilities();

        [Test]
        public void StagedChineseTimeoutDiagnosticsReachThePlayer()
        {
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer("加入房间失败",
                    new TimeoutException("连接超时（最后阶段：已通过 EOS 中继建链，正在握手…）。")),
                Is.EqualTo("加入房间失败：连接超时（最后阶段：已通过 EOS 中继建链，正在握手…）。"));
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer("加入房间失败", new TimeoutException("The operation has timed out.")),
                Is.EqualTo("加入房间失败：操作超时，请检查网络后重试。"));
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer(null, new TimeoutException("EOS 返回 Result.TimedOut 超时")),
                Is.EqualTo("操作超时，请检查网络后重试。"));
        }

        [Test]
        public void SdkJoinFailuresMapToSpecificChineseReasons()
        {
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer(null,
                new InvalidOperationException("加入 Steam Lobby 失败：k_EChatRoomEnterResponseFull")), Is.EqualTo("房间人数已满。"));
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer(null,
                new InvalidOperationException("加入 Steam Lobby 失败：k_EChatRoomEnterResponseDoesntExist")), Does.Contain("房间不存在或已关闭"));
            string invalid = LocalizedErrorCatalog.FormatExceptionForPlayer(null, new InvalidOperationException("EOS 设置房间号失败（InvalidParameters）。"));
            Assert.That(invalid, Is.EqualTo("房间号格式无效，请核对后重试。"));
            Assert.That(invalid, Does.Not.Contain("InvalidParameters"));
        }

        private RoomState NetworkRoomWithFreshGuest(RoomConfigurationService service)
        {
            var room = new RoomState { RoomId = "eos-room", HostPlayerId = 1, LocalPlayerId = 1 };
            room.Configuration.ContentPackHash = content.GetContentPackHash(room.Configuration);
            Assert.That(service.TryOccupySeat(room, new PlayerSeat
            {
                PlayerId = 1, SteamId = 101, PlayerName = "房主", NetworkClientId = 0, LobbyMemberPresent = true, TransportConnected = true, IdentityVerified = true,
                IsReady = true, ContentPackHash = Hash, RuleContractVersion = GameRuleConfiguration.CurrentRuleContractVersion
            }, out _), Is.True);
            // 与跨端房间一致：新客人入座时尚未提交本机内容与规则版本。
            Assert.That(service.TryOccupySeat(room, new PlayerSeat
            {
                PlayerId = 2, SteamId = 102, PlayerName = "客人", NetworkClientId = 1, LobbyMemberPresent = true, TransportConnected = true, IdentityVerified = true, IsReady = true
            }, out _), Is.True);
            return room;
        }

        private static RoomConfigurationMessage Report(RoomState room, IRoomContentCapabilityProvider capabilities, bool ready) =>
            RoomConfigurationMessage.Create(new SetRoomReadyRequest
            {
                CommandId = Guid.NewGuid().ToString("N"), RoomId = room.RoomId, RequestingPlayerId = 2,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision, IsUserReady = ready
            }, capabilities, room.Configuration);

        [Test]
        public void FreshGuestIsOnlyUnreadyUntilItReportsAnIncompatibleContentHash()
        {
            var service = new RoomConfigurationService(content);
            var room = NetworkRoomWithFreshGuest(service);
            Assert.That(service.TryValidateLaunch(room, out var reason), Is.False);
            Assert.That(reason, Is.EqualTo("player_not_ready"), "新客人刚进房不应误报内容版本不一致");

            int revision = room.StateRevision;
            var report = Report(room, new MissingContent(), false);
            Assert.That(report.ContentPackHash, Is.EqualTo(RoomConfigurationMessage.UnavailableContentPackHash));
            Assert.That(report.Execute(room, 2, service).Success, Is.True);
            Assert.That(room.StateRevision, Is.GreaterThan(revision), "版本上报需推送新快照");
            Assert.That(service.TryValidateLaunch(room, out reason), Is.False);
            Assert.That(reason, Is.EqualTo("content_version_mismatch"), "已上报不兼容时房主不能盲等");
        }

        [Test]
        public void CompatibleReportStaysUnreadyAndReadyThenLaunches()
        {
            var service = new RoomConfigurationService(content);
            var room = NetworkRoomWithFreshGuest(service);
            Assert.That(Report(room, content, false).Execute(room, 2, service).Success, Is.True);
            Assert.That(RoomConfigurationService.FindSlot(room, 2).Occupant.ContentPackHash, Is.EqualTo(Hash));
            Assert.That(service.TryValidateLaunch(room, out var reason), Is.False);
            Assert.That(reason, Is.EqualTo("player_not_ready"));
            Assert.That(Report(room, content, true).Execute(room, 2, service).Success, Is.True);
            Assert.That(service.TryValidateLaunch(room, out reason), Is.True, reason);
        }

        [Test]
        public void ConfigurationChangeInvalidatesStaleGuestReportInsteadOfFlaggingMismatch()
        {
            var service = new RoomConfigurationService(content);
            var room = NetworkRoomWithFreshGuest(service);
            RoomConfigurationService.FindSlot(room, 2).Occupant.ContentPackHash = "上次配置的指纹";
            Assert.That(service.TryOccupySeat(room, new PlayerSeat
            {
                PlayerId = 3, SteamId = 103, PlayerName = "新客人", NetworkClientId = 2, LobbyMemberPresent = true, TransportConnected = true, IdentityVerified = true, IsReady = true
            }, out _), Is.True);
            Assert.That(RoomConfigurationService.FindSlot(room, 2).Occupant.ContentPackHash, Is.Empty);
            Assert.That(service.TryValidateLaunch(room, out var reason), Is.False);
            Assert.That(reason, Is.EqualTo("player_not_ready"));
        }

        [Test]
        public void HotseatLaunchKeepsStrictVersionCheck()
        {
            var service = new RoomConfigurationService(content, localPlayers: true);
            var room = new RoomState { RoomId = "local", HostPlayerId = 1, LocalPlayerId = 1 };
            room.Configuration.ContentPackHash = content.GetContentPackHash(room.Configuration);
            Assert.That(service.TryOccupySeat(room, new PlayerSeat { PlayerId = 1, LobbyMemberPresent = true }, out _), Is.True);
            Assert.That(service.TryOccupySeat(room, new PlayerSeat { PlayerId = 2, LobbyMemberPresent = true }, out _), Is.True);
            Assert.That(service.TryValidateLaunch(room, out var reason), Is.True, reason);
            room.Seats[1].ContentPackHash = "stale";
            Assert.That(service.TryValidateLaunch(room, out reason), Is.False);
            Assert.That(reason, Is.EqualTo("content_version_mismatch"));
        }

        private sealed class MissingContent : IRoomContentCapabilityProvider
        {
            public string GetContentPackHash(GameRuleConfiguration configuration) => string.Empty;
            public bool TryValidate(GameRuleConfiguration configuration, out string reasonCode) { reasonCode = "content_not_ready"; return false; }
        }

#if UNITY_EDITOR_WIN
        [TestCase("房间号：0123456789abcdef0123456789ABCDEF\n", "0123456789abcdef0123456789ABCDEF")]
        [TestCase("  0123456789abcdef0123456789abcdef  ", "0123456789abcdef0123456789abcdef")]
        [TestCase("Steam 房间 109775241234567890", "109775241234567890")]
        [TestCase(" ab cd ", "abcd")]
        public void PastedRoomNumbersAreCleaned(string input, string expected)
        {
            var type = Type.GetType("YC.Infrastructure.Multiplayer.EosRoomService, Assembly-CSharp", true);
            var normalize = type.GetMethod("NormalizeRoomInput", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(normalize.Invoke(null, new object[] { input }), Is.EqualTo(expected));
        }

        [Test]
        public void EosChannelDefaultsToForcedRelay()
        {
            var type = Type.GetType("YC.Infrastructure.Multiplayer.EosMirrorTransport, Assembly-CSharp", true);
            var resolve = type.GetMethod("ResolveDefaultRelayPolicy", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            if (System.IO.File.Exists(System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "eos-allow-direct.txt")))
                Assert.Ignore("本机放置了直连对照开关文件。");
            Assert.That(resolve.Invoke(null, null).ToString(), Is.EqualTo("ForceRelays"));
        }
#endif
    }
}
