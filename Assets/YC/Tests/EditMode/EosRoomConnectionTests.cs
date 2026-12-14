#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using kcp2k;
using NUnit.Framework;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode
{
    public sealed class EosRoomConnectionTests
    {
        private const uint Cookie = 12345;
        [Test]
        public void DualTransportMapsEqualChildIdsToIndependentAuthenticatedSeats()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(
                "Assets/YC/Presentation/Prefabs/Infrastructure/NetworkRuntimeRoot.prefab");
            var mux = asset.GetComponent("CrossplayHostTransport");
            var runtime = asset.GetComponent("MirrorNetworkRuntime");
            Assert.That(mux, Is.Not.Null);
            Assert.That(runtime.GetType().GetField("dual", flags).GetValue(runtime), Is.SameAs(mux));
            var children = (Array)mux.GetType().GetField("transports", flags).GetValue(mux);
            Assert.That(children.GetValue(0), Is.SameAs(asset.GetComponent("EosMirrorTransport")));
            Assert.That(children.GetValue(1), Is.SameAs(runtime.GetType().GetField("steamTransport", flags).GetValue(runtime)));

            var obj = new UnityEngine.GameObject();
            obj.SetActive(false);
            try
            {
                var live = obj.AddComponent(runtime.GetType());
                var dual = obj.AddComponent(mux.GetType());
                live.GetType().GetField("dual", flags).SetValue(live, dual);
                live.GetType().GetProperty("ActiveTransport", flags).SetValue(live, dual);
                int Add(int index) => (int)dual.GetType().GetMethod("AddToLookup").Invoke(dual, new object[] { 7, index });
                var eos = Add(0);
                var steam = Add(1);
                Assert.That(eos, Is.Not.EqualTo(steam));
                var viaSteam = live.GetType().GetMethod("SteamPeer", flags);
                Assert.That(viaSteam.Invoke(live, new object[] { eos }), Is.False);
                Assert.That(viaSteam.Invoke(live, new object[] { steam }), Is.True);
                var bind = live.GetType().GetMethod("BindCrossplaySeat", flags);
                bind.Invoke(live, new object[] { eos, "eos:phone" });
                bind.Invoke(live, new object[] { steam, "steam:pc" });
                var resolve = live.GetType().GetMethod("CrossplaySeat", flags);
                Assert.That(resolve.Invoke(live, new object[] { eos }), Is.EqualTo("eos:phone"));
                Assert.That(resolve.Invoke(live, new object[] { steam }), Is.EqualTo("steam:pc"));
            }
            finally { UnityEngine.Object.DestroyImmediate(obj); }
        }

        [TestCase(false, 2)]
        [TestCase(true, 1)]
        public void ReturningPlayerPrefersPreviousSeatWithoutDisplacingAnotherPlayer(bool taken, int expected)
        {
            var room = new RoomState();
            var rules = new RoomConfigurationService();
            YC.Application.Sessions.PlayerSeat Player(int id) => new YC.Application.Sessions.PlayerSeat
                { PlayerId = id, OperatorId = "steam:" + id, LobbyMemberPresent = true };
            Assert.That(rules.TryOccupySeat(room, Player(1), out _), Is.True);
            Assert.That(rules.TryOccupySeat(room, Player(3), out _, 2), Is.True);
            rules.VacateSeat(room, 3);
            if (taken) Assert.That(rules.TryOccupySeat(room, Player(4), out _, 2), Is.True);
            Assert.That(rules.TryOccupySeat(room, Player(3), out _, 2), Is.True);
            Assert.That(room.SeatSlots[expected].Occupant.PlayerId, Is.EqualTo(3));
            if (taken) Assert.That(room.SeatSlots[2].Occupant.PlayerId, Is.EqualTo(4));
        }
        [Test]
        public void EosRoomAppliesProfileToSendingConnectionAndDeliversAvatarToGuestView()
        {
            var serviceType = Type.GetType("YC.Infrastructure.Multiplayer.EosRoomService, Assembly-CSharp", true);
            var runtimeType = Type.GetType("YC.Infrastructure.Multiplayer.MirrorNetworkRuntime, Assembly-CSharp", true);
            const BindingFlags members = BindingFlags.NonPublic | BindingFlags.Instance;
            object Service(RoomState room, bool host)
            {
                var service = Activator.CreateInstance(serviceType, members, null, new object[] { null }, null);
                serviceType.GetField("room", members).SetValue(service, room);
                serviceType.GetField("host", members).SetValue(service, host);
                return service;
            }
            var room = new RoomState { SupportsSeatProfiles = true };
            var slot = room.SeatSlots[1];
            slot.Status = "occupied";
            slot.Occupant = new YC.Application.Sessions.PlayerSeat { PlayerId = 2, NetworkClientId = 7,
                OperatorId = "eos:peer", IdentityVerified = true, TransportConnected = true, PlayerName = "玩家 2" };
            var host = Service(room, true);
            var root = new UnityEngine.GameObject("EOS 资料回调测试");
            root.SetActive(false);
            try
            {
                serviceType.GetField("runtime", members).SetValue(host, root.AddComponent(runtimeType));
                var handler = serviceType.GetMethod("OnProfile", members);
                var messageType = handler.GetParameters()[1].ParameterType;
                var msg = Activator.CreateInstance(messageType);
                string image = Convert.ToBase64String(new byte[RoomSteamProfile.AvatarBytes]);
                messageType.GetField("Name").SetValue(msg, "Steam 玩家");
                messageType.GetField("Avatar").SetValue(msg, image);
                handler.Invoke(host, new object[] { 8, msg });
                Assert.That(slot.Occupant.PlayerName, Is.EqualTo("玩家 2"));
                handler.Invoke(host, new object[] { 7, msg });
                Assert.That(slot.Occupant.PlayerName, Is.EqualTo("Steam 玩家"));
                Assert.That(slot.Occupant.RoomAvatar, Is.EqualTo(image));
                var guestRoom = Newtonsoft.Json.JsonConvert.DeserializeObject<RoomState>(Newtonsoft.Json.JsonConvert.SerializeObject(room));
                var guestSeat = guestRoom.Seats.Single();
                Assert.That(guestSeat.PlayerName, Is.EqualTo("Steam 玩家"));
                Assert.That(guestSeat.RoomAvatar, Is.Null);
                var guest = Service(guestRoom, false);
                serviceType.GetField("subscribedToAvatars", members).SetValue(guest, true);
                var receive = serviceType.GetMethod("OnAvatar", members);
                var avatarType = receive.GetParameters()[0].ParameterType;
                var avatar = Activator.CreateInstance(avatarType);
                avatarType.GetField("PlayerId").SetValue(avatar, 2);
                avatarType.GetField("Avatar").SetValue(avatar, image);
                receive.Invoke(guest, new[] { avatar });
                Assert.That(guestSeat.RoomAvatar, Is.EqualTo(image));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }
        [Test]
        public void SeatProfileAcceptsDelayedAvatarOnceAndPreservesEosSeatIdentity()
        {
            var seat = new YC.Application.Sessions.PlayerSeat { SteamId = 99, OperatorId = "eos:player", NetworkClientId = 3 };
            string image = Convert.ToBase64String(new byte[RoomSteamProfile.AvatarBytes]);
            Assert.That(RoomSteamProfile.TryApply(seat, "拓荒", null, false), Is.True);
            Assert.That(RoomSteamProfile.TryApply(seat, "冒名", image, true), Is.False);
            Assert.That(RoomSteamProfile.TryApply(seat, "拓荒", "损坏的头像", true), Is.False);
            Assert.That(RoomSteamProfile.TryApply(seat, "拓荒", image, true), Is.True);
            Assert.That(RoomSteamProfile.TryApply(seat, "拓荒", image, true), Is.False);
            Assert.That(seat.OperatorId, Is.EqualTo("eos:player"));
            Assert.That(seat.SteamId, Is.EqualTo(99UL));
            Assert.That(seat.NetworkClientId, Is.EqualTo(3UL));
            var room = new RoomState { SupportsSeatProfiles = true };
            room.SeatSlots[0].Occupant = seat;
            Assert.That(room.Clone().SupportsSeatProfiles, Is.True);
            Assert.That(room.Clone().SeatSlots[0].Occupant.RoomAvatar, Is.EqualTo(image));
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(room), Does.Not.Contain(image));
        }
        [Test]
        public void SteamLoginUsesPublisherAppAndOnlyEncodesReturnedTicketBytes()
        {
            var ticket = Type.GetType("YC.Infrastructure.Multiplayer.EosSteamTicket, Assembly-CSharp", true);
            var method = ticket.GetMethod("LoginAccount", Static);
            const ulong user = 76561198000000001UL;
            Assert.That(method.Invoke(null, new object[] { 480u, user }), Is.EqualTo(0UL));
            Assert.That(method.Invoke(null, new object[] { 123456u, user }), Is.EqualTo(user));
            Assert.That(method.Invoke(null, new object[] { 123456u, 0UL }), Is.EqualTo(0UL));
            Assert.That(ticket.GetMethod("EncodeTicket", Static).Invoke(null, new object[] { new byte[] { 0, 175, 255, 219 }, 3 }), Is.EqualTo("00AFFF"));
        }
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly Type Transport = Type.GetType("YC.Infrastructure.Multiplayer.EosMirrorTransport, Assembly-CSharp", true);
        private static readonly Type Lobby = Type.GetType("YC.Infrastructure.Multiplayer.EosLobby, Assembly-CSharp", true);
        private delegate bool ReadOpeningAttempt(ArraySegment<byte> packet, out uint attempt);
        private static readonly ReadOpeningAttempt OpeningAttempt =
            (ReadOpeningAttempt)Transport.GetMethod("TryReadOpeningAttempt", Static).CreateDelegate(typeof(ReadOpeningAttempt));
        private static readonly Func<ArraySegment<byte>, uint> ReadAttempt =
            (Func<ArraySegment<byte>, uint>)Transport.GetMethod("ReadAttempt", Static).CreateDelegate(typeof(Func<ArraySegment<byte>, uint>));

        private static KcpServerConnection Connection(List<byte[]> sent, uint cookie = Cookie)
        {
            return new KcpServerConnection(_ => { }, (_, __) => { }, () => { },
                (code, reason) => Assert.Fail($"{code} {reason}"), data => sent.Add(data.ToArray()),
                new KcpConfig(), cookie, null);
        }

        [Test]
        public void ReliableRetryKeepsKcpSequenceAndOnlyPromotesItsFirstRepeat()
        {
            var type = Transport.GetNestedType("RetryDelivery", BindingFlags.NonPublic);
            var tracker = Activator.CreateInstance(type, true);
            var observe = (Func<ArraySegment<byte>, bool>)type.GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)
                .CreateDelegate(typeof(Func<ArraySegment<byte>, bool>), tracker);
            var sent = new List<byte[]>();
            var client = Connection(sent);
            client.SendHello();
            client.TickOutgoing();
            var hello = sent.Single(p => OpeningAttempt(new ArraySegment<byte>(p), out _));
            var original = (byte[])hello.Clone();
            var packet = new ArraySegment<byte>(hello);
            Assert.That(observe(packet), Is.False);
            Assert.That(observe(packet), Is.True);
            Assert.That(observe(packet), Is.False);
            Assert.That(hello, Is.EqualTo(original));
            var ack = (byte[])hello.Clone();
            ack[KcpPeer.METADATA_SIZE + 4] = Kcp.CMD_ACK;
            Assert.That(observe(new ArraySegment<byte>(ack)), Is.False);
        }

        [Test]
        public void OnlyOpeningHelloCreatesPeerAndAllDisconnectCopiesAreIgnored()
        {
            var sent = new List<byte[]>();
            var client = Connection(sent);
            client.SendHello();
            client.TickOutgoing();
            var hello = sent.Single(p => OpeningAttempt(new ArraySegment<byte>(p), out var attempt) && attempt == Cookie);
            var padded = new byte[hello.Length + 8];
            Array.Copy(hello, 0, padded, 4, hello.Length);
            Assert.That(OpeningAttempt(new ArraySegment<byte>(padded, 4, hello.Length), out var firstAttempt), Is.True);
            Assert.That(firstAttempt, Is.EqualTo(Cookie));
            Assert.That(OpeningAttempt(new ArraySegment<byte>(hello, 0, hello.Length - 1), out _), Is.False);

            var replies = new List<byte[]>();
            var host = Connection(replies);
            host.RawInput(new ArraySegment<byte>(hello));
            host.TickIncoming();
            host.TickOutgoing();
            Assert.That(replies.Any(p => OpeningAttempt(new ArraySegment<byte>(p), out var attempt) && attempt == Cookie), Is.True);
            sent.Clear();
            client.Disconnect();
            Assert.That(sent.Count, Is.GreaterThan(1));
            Assert.That(sent.Any(p => OpeningAttempt(new ArraySegment<byte>(p), out _)), Is.False);
            var retry = new List<byte[]>();
            var next = Connection(retry, Cookie + 1);
            next.SendHello();
            next.TickOutgoing();
            var nextHello = retry.Single(p => OpeningAttempt(new ArraySegment<byte>(p), out _));
            var nextAttempt = ReadAttempt(new ArraySegment<byte>(nextHello));
            Assert.That(nextAttempt, Is.EqualTo(Cookie + 1));
            Assert.That(sent.All(p => ReadAttempt(new ArraySegment<byte>(p)) != nextAttempt), Is.True);
        }

        [Test]
        public void LateFourthMemberCanBeVerifiedWithoutEvictingOtherPlayers()
        {
            var roster = new EosLobbyRoster<string>();
            Assert.That(roster.TryMerge(new HashSet<string> { "host", "one", "two" }, "host", "host"), Is.True);
            Assert.That(roster.TryMerge(new HashSet<string> { "four" }, "host", "host"), Is.False);
            Assert.That(roster.Members.Contains("four"), Is.False);
            Assert.That(roster.TryMerge(new HashSet<string> { "host", "four" }, "host", "host"), Is.True);
            roster.MemberChanged("four", true);
            Assert.That(roster.Members, Is.EquivalentTo(new[] { "host", "one", "two", "four" }));
        }

        [Test]
        public void KickOverridesStaleSnapshotUntilNewJoinNotification()
        {
            var roster = new EosLobbyRoster<string>();
            roster.MemberChanged("remote", false);
            Assert.That(roster.TryMerge(new HashSet<string> { "host", "remote" }, "host", "host"), Is.True);
            Assert.That(roster.Members.Contains("remote"), Is.False);
            roster.MemberChanged("remote", true);
            Assert.That(roster.TryMerge(new HashSet<string> { "host" }, "host", "host"), Is.True);
            Assert.That(roster.Members.Contains("remote"), Is.True);
        }

        [Test]
        public void RoomVersionIsCheckedBeforeJoining()
        {
            var verify = (Action<string, string, string>)Lobby.GetMethod("VerifyRoom", Static)
                .CreateDelegate(typeof(Action<string, string, string>));
            var bucket = (string)Lobby.GetField("Bucket", Static).GetValue(null);
            verify("room", "room", bucket);
            foreach (var other in new[] { "NoMadCity-Mirror-1", "NoMadCity-Mirror-Room-999" })
                Assert.That(Assert.Throws<InvalidOperationException>(() => verify("room", "room", other)).Message, Does.Contain("版本"));
            Assert.That(Assert.Throws<InvalidOperationException>(() => verify("room", "other", bucket)).Message, Does.Contain("房间号"));
        }

        [Test]
        public void EosJoinPhaseTimeoutsAreStrictlyShorterThanSessionConnectionTimeout()
        {
            int connectionTimeout = (int)Transport.GetField("ConnectionTimeoutMs", Static).GetValue(null);
            int lobbyOpenTimeout = (int)Transport.GetField("LobbyOpenTimeoutMs", Static).GetValue(null);
            int seatAdmissionTimeout = (int)Transport.GetField("SeatAdmissionTimeoutMs", Static).GetValue(null);
            long relayUpgradeDelay = (long)Transport.GetField("RelayUpgradeDelayMs", Static).GetValue(null);

            Assert.That(lobbyOpenTimeout, Is.GreaterThan(0).And.LessThan(connectionTimeout));
            Assert.That(seatAdmissionTimeout, Is.GreaterThan(0).And.LessThan(connectionTimeout));
            Assert.That(relayUpgradeDelay, Is.GreaterThan(0).And.LessThan(seatAdmissionTimeout));
        }

        [Test]
        public void SteamCrossplayHostSeatMatchesEosAndSteamHostIdentitiesForClientReconnect()
        {
            var serviceType = Type.GetType("YC.Infrastructure.Multiplayer.EosRoomService, Assembly-CSharp", true);
            var matcher = serviceType.GetMethod("HasMatchingSteamCrossplayHost", Static);
            Assert.That(matcher, Is.Not.Null);

            var eosHostRoom = new RoomState { HostPlayerId = 1 };
            eosHostRoom.SeatSlots[0].Status = "occupied";
            eosHostRoom.SeatSlots[0].Occupant = new YC.Application.Sessions.PlayerSeat { PlayerId = 1, OperatorId = "eos:host-puid-123" };
            Assert.That(matcher.Invoke(null, new object[] { eosHostRoom, 76561198000000101UL }), Is.True);

            var steamHostRoom = new RoomState { HostPlayerId = 1 };
            steamHostRoom.SeatSlots[0].Status = "occupied";
            steamHostRoom.SeatSlots[0].Occupant = new YC.Application.Sessions.PlayerSeat { PlayerId = 1, OperatorId = "steam:76561198000000101" };
            Assert.That(matcher.Invoke(null, new object[] { steamHostRoom, 76561198000000101UL }), Is.True);
            Assert.That(matcher.Invoke(null, new object[] { steamHostRoom, 76561198000000999UL }), Is.False);

            var emptyHostRoom = new RoomState { HostPlayerId = 1 };
            Assert.That(matcher.Invoke(null, new object[] { emptyHostRoom, 76561198000000101UL }), Is.False);
        }

        [Test]
        public void WindowExecutionCodecHashReuseAndLightCopiesPreserveDigests()
        {
            string h1 = YC.Application.Sessions.WindowExecutionCodec.Hash("a", "b", "123");
            string h2 = YC.Application.Sessions.WindowExecutionCodec.Hash("a", "b", "123");
            string h3 = YC.Application.Sessions.WindowExecutionCodec.Hash("a", "b", "124");
            Assert.That(h1, Is.EqualTo(h2));
            Assert.That(h1.Length, Is.EqualTo(64));
            Assert.That(h1, Is.Not.EqualTo(h3));

            var seal = new YC.Application.Sessions.WindowExecutionSeal
            {
                GrantId = "g1", OperationCount = 3, GlobalSequence = 10,
                PrefixDigest = h1, RuleDigest = h2, WindowProgressDigest = h3, Reason = "window_end"
            };
            seal.SealDigest = YC.Application.Sessions.WindowExecutionCodec.SealDigest(seal);
            var copy = YC.Application.Sessions.WindowExecutionCodec.Copy(seal);
            Assert.That(copy, Is.Not.SameAs(seal));
            Assert.That(copy.SealDigest, Is.EqualTo(seal.SealDigest));
            Assert.That(YC.Application.Sessions.WindowExecutionCodec.SealDigest(copy), Is.EqualTo(seal.SealDigest));
        }

        [Test]
        public void EosTransientErrorClassificationAndFreshAttemptGeneration()
        {
            var sessionType = Type.GetType("YC.Infrastructure.Multiplayer.EosGuestSession, Assembly-CSharp", true);
            var isTransientLogin = sessionType.GetMethod("IsTransientLoginError", Static);
            var isTransientFind = Lobby.GetMethod("IsTransientLobbyFindError", Static);
            var nextAttempt = Transport.GetMethod("NextAttempt", Static);
            var resultType = Type.GetType("Epic.OnlineServices.Result, com.playeveryware.eos.core", false)
                ?? isTransientLogin.GetParameters()[0].ParameterType;

            object R(string name) => Enum.Parse(resultType, name);

            Assert.That(isTransientLogin.Invoke(null, new[] { R("TimedOut") }), Is.True);
            Assert.That(isTransientLogin.Invoke(null, new[] { R("NoConnection") }), Is.True);
            Assert.That(isTransientLogin.Invoke(null, new[] { R("TooManyRequests") }), Is.True);
            Assert.That(isTransientLogin.Invoke(null, new[] { R("ServiceFailure") }), Is.True);
            Assert.That(isTransientLogin.Invoke(null, new[] { R("InvalidParameters") }), Is.False);

            Assert.That(isTransientFind.Invoke(null, new[] { R("NotFound") }), Is.True);
            Assert.That(isTransientFind.Invoke(null, new[] { R("TimedOut") }), Is.True);
            Assert.That(isTransientFind.Invoke(null, new[] { R("NoConnection") }), Is.True);
            Assert.That(isTransientFind.Invoke(null, new[] { R("LobbyTooManyPlayers") }), Is.False);

            uint first = (uint)nextAttempt.Invoke(null, new object[] { 0u });
            Assert.That(first, Is.Not.EqualTo(0u));
            for (int i = 0; i < 16; i++)
            {
                uint next = (uint)nextAttempt.Invoke(null, new object[] { first });
                Assert.That(next, Is.Not.EqualTo(0u));
                Assert.That(next, Is.Not.EqualTo(first));
                first = next;
            }
        }

        [Test]
        public void EosTransportUsesRelaxedHeartbeatAndReconnectTimeoutsWhileSteamKeepsDefaults()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var runtimeType = Type.GetType("YC.Infrastructure.Multiplayer.MirrorNetworkRuntime, Assembly-CSharp", true);
            var muxType = Type.GetType("YC.Infrastructure.Multiplayer.CrossplayHostTransport, Assembly-CSharp", true);
            var serviceType = Type.GetType("YC.Infrastructure.Multiplayer.EosRoomService, Assembly-CSharp", true);

            Assert.That((long)Transport.GetField("InterruptedGraceMs", Static).GetValue(null), Is.EqualTo(20_000L));
            Assert.That((long)Transport.GetField("ClosedRecoveryGraceMs", Static).GetValue(null), Is.EqualTo(12_000L));
            Assert.That((int)serviceType.GetField("JoinBudgetMs", Static).GetValue(null), Is.EqualTo(60_000));

            var obj = new UnityEngine.GameObject("EOS 超时策略测试");
            obj.SetActive(false);
            try
            {
                var runtime = obj.AddComponent(runtimeType);
                var eos = obj.AddComponent(Transport);
                var dual = obj.AddComponent(muxType);
                runtimeType.GetField("eosTransport", flags).SetValue(runtime, eos);
                runtimeType.GetField("dual", flags).SetValue(runtime, dual);

                var resolveClientHb = runtimeType.GetMethod("ResolveClientHeartbeatTimeoutSeconds", flags);
                var resolveServerHb = runtimeType.GetMethod("ResolveServerClientHeartbeatTimeoutSeconds", flags);
                var resolveReconnect = runtimeType.GetMethod("ResolveClientReconnectAttemptTimeoutSeconds", flags);
                var activeProp = runtimeType.GetProperty("ActiveTransport", flags);

                // 默认非 EOS（Steam / Local）保持 15s / 18s / 10s
                activeProp.SetValue(runtime, null);
                Assert.That((float)resolveClientHb.Invoke(runtime, null), Is.EqualTo(15f));
                Assert.That((float)resolveServerHb.Invoke(runtime, new object[] { 1 }), Is.EqualTo(18f));
                Assert.That((float)resolveReconnect.Invoke(runtime, null), Is.EqualTo(10f));

                // 纯 EOS 通道切到 28s / 32s / 22s
                activeProp.SetValue(runtime, eos);
                Assert.That((float)resolveClientHb.Invoke(runtime, null), Is.EqualTo(28f));
                Assert.That((float)resolveServerHb.Invoke(runtime, new object[] { 1 }), Is.EqualTo(32f));
                Assert.That((float)resolveReconnect.Invoke(runtime, null), Is.EqualTo(22f));

                // 跨端双通道房主按来源区分：EOS 远端 32s，Steam 远端 18s
                activeProp.SetValue(runtime, dual);
                var addLookup = muxType.GetMethod("AddToLookup");
                int eosConn = (int)addLookup.Invoke(dual, new object[] { 5, 0 });
                int steamConn = (int)addLookup.Invoke(dual, new object[] { 5, 1 });
                Assert.That((float)resolveServerHb.Invoke(runtime, new object[] { eosConn }), Is.EqualTo(32f));
                Assert.That((float)resolveServerHb.Invoke(runtime, new object[] { steamConn }), Is.EqualTo(18f));
            }
            finally { UnityEngine.Object.DestroyImmediate(obj); }
        }
    }
}
#endif
