using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Sessions;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode
{
    // 隔离展示回归：使用真实预制体和 v2 存档结构，不替代正常流程画面验收。
    public sealed class MatchSaveWindowDetailsTests
    {
        [TestCase("当前行动者", "席位名")]
        [TestCase("", "席位名")]
        [TestCase("", "")]
        public void DetailsReadV2ArchiveAndKeepCurrentPlayerSeparateFromLocalResources(string name, string seatName)
        {
            var sessions = DeterministicSimulationCoordinatorTests.CreateFormalSessions(out _, true);
            var data = MatchSaveResumeTests.FromSession(sessions[0], LaunchMode.Local, 1);
            var archive = JObject.Parse(data.ArchiveJson);
            var state = archive["Snapshot"]["State"];
            state["ActionRound"] = 2;
            state["CurrentPlayerId"] = 2;
            var players = (JArray)state["Players"];
            var current = players.Single(player => (int)player["PlayerId"] == 2);
            current["Name"] = name;
            data.Seats.Single(seat => seat.PlayerId == 2).PlayerName = seatName;
            var local = players.Single(player => (int)player["PlayerId"] == 1);
            local["Score"] = 7;
            local["Resources"] = new JObject { ["Originium"] = 11, ["OriginiumShard"] = 12,
                ["Iron"] = 13, ["PureOriginium"] = 14, ["GoldVoucher"] = 15 };
            current["Score"] = 18;
            current["Resources"] = new JObject { ["Originium"] = 91, ["OriginiumShard"] = 92,
                ["Iron"] = 93, ["PureOriginium"] = 94, ["GoldVoucher"] = 95 };
            data.ArchiveJson = archive.ToString(Formatting.None);
            data.Preview = null;
            data.Validate();
            string before = JsonConvert.SerializeObject(data);

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Resources/MatchSaveWindow.prefab");
            var root = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            try
            {
                var type = Type.GetType("YC.Presentation.MatchSaveWindowView, Assembly-CSharp", true);
                var view = root.GetComponent(type);
                var refresh = type.GetMethod("RefreshRowDetails", BindingFlags.NonPublic | BindingFlags.Instance);
                var names = Field<Text[]>(view, "rowPlayerNames");
                var icons = Field<Image[]>(view, "rowPlayerIcons");
                var resources = Field<Text[]>(view, "rowResources");
                var rows = Field<Button[]>(view, "rows");
                Assert.That(names.Length, Is.EqualTo(rows.Length));
                Assert.That(icons.Length, Is.EqualTo(rows.Length));
                Assert.That(resources.Length, Is.EqualTo(rows.Length));
                string expectedName = name.Length > 0 ? name : seatName.Length > 0 ? seatName
                    : string.Format(Field<string>(view, "unnamedPlayerFormat"), 2);
                for (int index = 0; index < rows.Length; index++)
                {
                    Assert.That((int)refresh.Invoke(view, new object[] { index, data }), Is.EqualTo(2));
                    Assert.That(names[index].text, Is.EqualTo(expectedName));
                    Assert.That(icons[index].sprite, Is.SameAs(Field<Sprite[]>(view, "playerMarkerSprites")[(int)current["Color"]]));
                    Assert.That(icons[index].sprite, Is.Not.Null);
                    Assert.That(resources[index].text,
                        Is.EqualTo("18分　" + string.Format(Field<string>(view, "resourceFormat"), 91, 92, 93, 94, 95)));
                    data.Mode = LaunchMode.Host;
                    Assert.That((int)refresh.Invoke(view, new object[] { index, data }), Is.EqualTo(2));
                    Assert.That(resources[index].text,
                        Is.EqualTo("本机 7分　" + string.Format(Field<string>(view, "resourceFormat"), 11, 12, 13, 14, 15)));
                    data.Mode = LaunchMode.Local;
                    Assert.That(names[index].gameObject.activeSelf && icons[index].gameObject.activeSelf && resources[index].gameObject.activeSelf, Is.True);
                    refresh.Invoke(view, new object[] { index, null });
                    Assert.That(names[index].text, Is.Empty);
                    Assert.That(resources[index].text, Is.Empty);
                    Assert.That(icons[index].sprite, Is.Null);
                    Assert.That(names[index].gameObject.activeSelf || icons[index].gameObject.activeSelf || resources[index].gameObject.activeSelf, Is.False);
                }
                Assert.That(JsonConvert.SerializeObject(data), Is.EqualTo(before), "预览不得改变规则原包及联机确认边界");
                Assert.That(type.GetMethod("OpenSaveFailure", BindingFlags.Public | BindingFlags.Static), Is.Not.Null);
                type.GetMethod("EnsureRowCapacity", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(view, new object[] { 9 });
                var widgets = (System.Collections.IList)type.GetField("rowWidgets", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(view);
                Assert.That(widgets.Count, Is.EqualTo(9));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void ResumeSeatsModeConfirmAssignsWaitingMembersThroughWindowView()
        {
            var save = MatchSaveResumeTests.Save(1);
            foreach (var seat in save.Seats) seat.SteamId = LocalMirrorIdentity.ForPlayer(seat.PlayerId);
            save.HostSteamId = LocalMirrorIdentity.ForPlayer(1);
            save.LocalTestNetwork = true;

            using var backend = new NetworkRoomService(false, new MatchSaveResumeTests.Capabilities(save.ContentHash));
            var resume = ResumeRoomOptions.FromSave(save).ForHost(s => s.OperatorId == "operator-1");
            backend.CreateRoom("房主", 3, resume, resume.HostSeat.OperatorId);
            var subA = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter()) { OperatorId = "sub-a", PlayerName = "替补甲" };
            var subB = new NetworkRoomService.ClientConnection(new StringReader(""), new StringWriter()) { OperatorId = "sub-b", PlayerName = "替补乙" };
            Assert.That(backend.AssignSeat(subA.PlayerName, subA), Is.Zero);
            Assert.That(backend.AssignSeat(subB.PlayerName, subB), Is.Zero);

            const BindingFlags privateStatic = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
            var providerType = Type.GetType("YC.Infrastructure.Multiplayer.OnlineRoomServiceProvider, Assembly-CSharp", true);
            var activeField = providerType.GetField("active", privateStatic);
            var windowViewType = Type.GetType("YC.Presentation.MatchSaveWindowView, Assembly-CSharp", true);
            var activeWindowField = windowViewType.GetField("activeWindow", privateStatic);

            var previousService = activeField.GetValue(null);
            var previousWindow = activeWindowField.GetValue(null) as Component;
            Component openedView = null;
            try
            {
                activeWindowField.SetValue(null, null);
                activeField.SetValue(null, new StubResumableRoomService(backend));

                windowViewType.GetMethod("OpenSeats", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
                openedView = (Component)activeWindowField.GetValue(null);
                Assert.That(openedView, Is.Not.Null, "房主在续局等待房间中打开续局席位窗口应成功实例化");

                // EditMode 下 Instantiate 不会触发普通 MonoBehaviour.Awake，显式调用以绑定 window.Confirmed 与 nextMemberButton。
                windowViewType.GetMethod("Awake", privateInstance).Invoke(openedView, null);

                var rows = Field<Button[]>(openedView, "rows");
                var nextMemberButton = Field<Button>(openedView, "nextMemberButton");
                var genericWindow = Field<Component>(openedView, "window");
                var genericType = genericWindow.GetType();
                var confirmButton = (Button)genericType.GetProperty("ConfirmButton", BindingFlags.Public | BindingFlags.Instance).GetValue(genericWindow);
                var confirmMethod = genericType.GetMethod("Confirm", BindingFlags.Public | BindingFlags.Instance);

                Assert.That(confirmButton.interactable, Is.False);
                Assert.That(nextMemberButton.interactable, Is.True);

                var currentRoom = backend.GetCurrentRoom();
                int hostRow = currentRoom.Seats.FindIndex(s => s.PlayerId == 1);
                int seat2Row = currentRoom.Seats.FindIndex(s => s.PlayerId == 2);
                int seat3Row = currentRoom.Seats.FindIndex(s => s.PlayerId == 3);

                rows[hostRow].onClick.Invoke();
                Assert.That(confirmButton.interactable, Is.False, "房主自身已到场席位不可被替补覆盖");

                nextMemberButton.onClick.Invoke();
                rows[seat2Row].onClick.Invoke();
                Assert.That(confirmButton.interactable, Is.True, "选中缺席席位且有待分配成员时确认按钮应可点击");

                confirmMethod.Invoke(genericWindow, null);
                var afterFirst = backend.GetCurrentRoom();
                Assert.That(afterFirst.Seats.Single(s => s.PlayerId == 2).OperatorId, Is.EqualTo("sub-b"));
                Assert.That(afterFirst.Seats.Single(s => s.PlayerId == 2).LobbyMemberPresent, Is.True);
                Assert.That(afterFirst.WaitingMembers.Select(m => m.MemberId), Is.EqualTo(new[] { "sub-a" }));
                Assert.That(confirmButton.interactable, Is.False);

                rows[seat3Row].onClick.Invoke();
                Assert.That(confirmButton.interactable, Is.True);
                confirmMethod.Invoke(genericWindow, null);
                var afterSecond = backend.GetCurrentRoom();
                Assert.That(afterSecond.Seats.Single(s => s.PlayerId == 3).OperatorId, Is.EqualTo("sub-a"));
                Assert.That(afterSecond.Seats.Single(s => s.PlayerId == 3).LobbyMemberPresent, Is.True);
                Assert.That(afterSecond.WaitingMembers, Is.Empty);
            }
            finally
            {
                if (openedView != null) UnityEngine.Object.DestroyImmediate(openedView.gameObject);
                activeWindowField.SetValue(null, previousWindow);
                activeField.SetValue(null, previousService);
            }
        }

        private sealed class StubResumableRoomService : IResumableOnlineRoomService
        {
            private readonly NetworkRoomService inner;
            public StubResumableRoomService(NetworkRoomService inner) { this.inner = inner; }
            public bool SupportsFriendInvites => false;
            public bool HasPendingLobbyJoinRequest => false;
            public event Action<RoomState> RoomUpdated { add { } remove { } }
            public event Action<RoomState> GameStarted { add { } remove { } }
            public event Action RoomDisbanded { add { } remove { } }
            public event Action<string> ErrorOccurred { add { } remove { } }
            public event Action<string> LobbyJoinRequested { add { } remove { } }
            public void Initialize() { }
            public Task<RoomState> CreateRoomAsync(string hostPlayerName, int playerCount) => throw new NotSupportedException();
            public Task<RoomState> CreateResumeRoomAsync(ResumeRoomOptions options) => throw new NotSupportedException();
            public void AssignResumeSeat(string memberId, int playerId) => inner.AssignResumeSeat(memberId, playerId);
            public Task<RoomState> JoinRoomAsync(string roomId, string playerName) => throw new NotSupportedException();
            public Task StartGameAsync() => throw new NotSupportedException();
            public Task<RoomConfigurationResult> ChangeConfigurationAsync(ChangeRoomConfigurationRequest request) => throw new NotSupportedException();
            public Task<RoomConfigurationResult> SetReadyAsync(SetRoomReadyRequest request) => throw new NotSupportedException();
            public Task<RoomConfigurationResult> SetSeatStatusAsync(SetRoomSeatStatusRequest request) => throw new NotSupportedException();
            public Task<RoomConfigurationResult> RequestSeatSwapAsync(RequestRoomSeatSwapRequest request) => throw new NotSupportedException();
            public Task<RoomConfigurationResult> ConfirmSeatSwapAsync(ConfirmRoomSeatSwapRequest request) => throw new NotSupportedException();
            public Task<RoomConfigurationResult> StartConfiguredGameAsync(StartConfiguredGameRequest request) => throw new NotSupportedException();
            public void InviteFriends() { }
            public bool TryConsumePendingLobbyJoinRequest(out string lobbyId) { lobbyId = null; return false; }
            public RoomState GetCurrentRoom() => inner.GetCurrentRoom();
            public void Shutdown() { }
            public void Dispose() { }
        }

        private static T Field<T>(object target, string name) => (T)target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(target);
    }
}
