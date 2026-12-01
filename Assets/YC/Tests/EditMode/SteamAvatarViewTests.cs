using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Sessions;
using YC.Infrastructure.Multiplayer;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Tests.EditMode
{
    public sealed class SteamAvatarViewTests
    {
        private static Type ViewType => Type.GetType("YC.Presentation.SteamAvatarView, Assembly-CSharp", true);
        private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

        private static Texture Portrait(GameState state, GameStateView visible, PlayerColor color)
        {
            var type = ViewType.Assembly.GetType("YC.Presentation.EntrepreneurPortraits", true);
            return (Texture)type.GetMethod("ForPlayer", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { state, visible, 3, color });
        }

        [TestCase(PlayerColor.Red, "A01")]
        [TestCase(PlayerColor.Green, "D09")]
        [TestCase(PlayerColor.Blue, "P09")]
        [TestCase(PlayerColor.Yellow, "M13")]
        public void WithoutEntrepreneursUsesThePlayerColor(PlayerColor color, string expected)
        {
            var portrait = Portrait(new GameState(), null, color);
            Assert.That(portrait, Is.Not.Null);
            Assert.That(portrait.name, Is.EqualTo(expected));
        }

        [TestCase("A01")]
        [TestCase("D09")]
        [TestCase("P09")]
        [TestCase("M13")]
        [TestCase("T09")]
        public void SelectedIdentityFollowsThePlayerAndItsVisibleProjection(string expected)
        {
            string selected = "entrepreneur.ability." + expected;
            var state = new GameState { RuleConfiguration = new GameRuleConfiguration { RuleModeId = "entrepreneur" },
                EntrepreneurSetup = new EntrepreneurSetupState() };
            state.EntrepreneurSetup.Players.Add(new EntrepreneurPlayerSetup { PlayerId = 1, DefinitionId = "entrepreneur.ability.T09" });
            state.EntrepreneurSetup.Players.Add(new EntrepreneurPlayerSetup { PlayerId = 3, DefinitionId = selected });
            Assert.That(Portrait(state, null, PlayerColor.Blue)?.name, Is.EqualTo(expected));
            var view = new GameStateView { Entrepreneurs = new EntrepreneurStateView { Enabled = true } };
            Assert.That(Portrait(state, view, PlayerColor.Red), Is.Null);
            view.Entrepreneurs.Players.Add(new EntrepreneurPlayerView { PlayerId = 3, DefinitionId = selected });
            Assert.That(Portrait(null, view, PlayerColor.Red)?.name, Is.EqualTo(expected));
            view.Entrepreneurs.Players[0].DefinitionId = "diy.entrepreneur";
            Assert.That(Portrait(null, view, PlayerColor.Red), Is.Null);
        }

        [Test]
        public void EosAvatarComesFromRoomAndGuestRebindingClearsIt()
        {
            var root = new GameObject("EOS 席位头像");
            try
            {
                var image = new GameObject("头像", typeof(RectTransform), typeof(RawImage)).GetComponent<RawImage>();
                image.transform.SetParent(root.transform);
                var view = root.AddComponent(ViewType);
                Field(view, "avatar").SetValue(view, image);
                var seat = new PlayerSeat { OperatorId = "eos:test", SteamId = 1, RoomAvatar = Convert.ToBase64String(new byte[RoomSteamProfile.AvatarBytes]) };
                var bind = ViewType.GetMethod("BindSeat");
                var portrait = Portrait(null, null, PlayerColor.Red);
                bind.Invoke(view, new object[] { seat, portrait });
                Assert.That(image.texture.width, Is.EqualTo(RoomSteamProfile.AvatarSize));
                var texture = image.texture;
                bind.Invoke(view, new object[] { seat.Clone(), null });
                Assert.That(image.texture, Is.SameAs(texture));
                seat.RoomAvatar = null;
                bind.Invoke(view, new object[] { seat, portrait });
                Assert.That(image.texture, Is.SameAs(portrait));
                bind.Invoke(view, new object[] { null, null });
                Assert.That(image.texture, Is.Null);
                Assert.That(RoomSteamProfile.DecodeAvatar(new string('!', 5464)), Is.Null);
                Assert.That(RoomSteamProfile.DisplayName("  <b>拓荒</b>\n"), Is.EqualTo("＜b＞拓荒＜/b＞"));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void RebindingAndReopeningClearPreviousAvatarAndRestorePlaceholder()
        {
            var root = new GameObject("头像绑定测试"); root.SetActive(false);
            var imageObject = new GameObject("头像", typeof(RectTransform), typeof(RawImage));
            imageObject.transform.SetParent(root.transform, false);
            var placeholder = new GameObject("现有占位"); placeholder.transform.SetParent(root.transform, false);
            var image = imageObject.GetComponent<RawImage>();
            var texture = new Texture2D(2, 2);
            try
            {
                var view = root.AddComponent(ViewType);
                Field(view, "avatar").SetValue(view, image);
                Field(view, "emptyAvatar").SetValue(view, placeholder);
                root.SetActive(true);
                void Bind(ulong id, Texture supplied) => ViewType.GetMethod("Bind").Invoke(view, new object[] { id, supplied });
                Bind(10, texture);
                Assert.That(image.texture, Is.SameAs(texture));
                Assert.That(imageObject.activeSelf, Is.True);
                Assert.That(placeholder.activeSelf, Is.False);
                root.SetActive(false);
                Bind(0, null);
                root.SetActive(true);
                Assert.That(image.texture, Is.Null);
                Assert.That(imageObject.activeSelf, Is.False);
                Assert.That(placeholder.activeSelf, Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(root); UnityEngine.Object.DestroyImmediate(texture); }
        }

        [TestCase("Assets/YC/Presentation/Prefabs/StartMenu/StartMenuRoot.prefab", 4)]
        [TestCase("Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab", 3)]
        [TestCase("Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/PlayerSelectionPage.prefab", 1)]
        public void AvatarPrefabsHaveDisplayBindingsWithoutInterceptingClicks(string path, int expected)
        {
            Check(AssetDatabase.LoadAssetAtPath<GameObject>(path).GetComponentsInChildren(ViewType, true), expected);
        }

        [TestCase("Assets/Scenes/StartScene.unity", 4)]
        [TestCase("Assets/Scenes/SampleScene.unity", 3)]
        [TestCase("Assets/Scenes/ThreePlayerScene.unity", 3)]
        public void ActualSceneInstancesRetainAvatarBindings(string path, int expected)
        {
            // 只读检查实际场景实例及其覆盖，不保存场景，不运行任何生成器。
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try { Check(scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren(ViewType, true)).ToArray(), expected); }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }

        private static void Check(Component[] views, int expected)
        {
            Assert.That(views.Length, Is.EqualTo(expected));
            foreach (var view in views)
            {
                Assert.That((bool)ViewType.GetProperty("IsConfigured").GetValue(view), Is.True);
                var image = (RawImage)Field(view, "avatar").GetValue(view);
                Assert.That(image.raycastTarget, Is.False, "头像不应抢占换座、查看城市或选择玩家的点击。");
                Assert.That(image.transform.IsChildOf(view.transform), Is.True);
            }
        }
    }
}
