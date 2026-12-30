using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.PlayMode.ExpansionRules
{
    public sealed class RoomBotUiAcceptanceTests
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static void AssertIsolationArguments()
        {
            var arguments = Environment.GetCommandLineArgs();
            Assert.That(arguments.Any(arg => arg.StartsWith("--yc-performance-save-root=", StringComparison.Ordinal)),
                Is.True, "运行房间人机夹具必须指定隔离存档目录 --yc-performance-save-root=<绝对路径>。");
            Assert.That(arguments.Any(arg => arg.StartsWith("--yc-test-content-root=", StringComparison.Ordinal)),
                Is.True, "运行房间人机夹具必须指定隔离配置目录 --yc-test-content-root=<绝对路径>。");
        }

        private static IEnumerator Idle(Component controller)
        {
            var deadline = Time.realtimeSinceStartup + 10f;
            while (((bool)GameplayPageAcceptanceFixture.Read(controller, "roomRequestPending") ||
                    (bool)GameplayPageAcceptanceFixture.Read(controller, "joiningRoom")) &&
                   Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }
            Assert.That((bool)GameplayPageAcceptanceFixture.Read(controller, "roomRequestPending"), Is.False);
            Assert.That((bool)GameplayPageAcceptanceFixture.Read(controller, "joiningRoom"), Is.False);
            yield return GameplayPageAcceptanceFixture.Settle();
        }

        private static GameObject FindNamedChild(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.Ordinal)) return root.gameObject;
            for (var i = 0; i < root.childCount; i++)
            {
                var found = FindNamedChild(root.GetChild(i), targetName);
                if (found != null) return found;
            }
            return null;
        }

        private static IEnumerator WaitForTransition()
        {
            var type = HotseatUiInputDriver.RuntimeType("YC.Presentation.SceneTransitionContext");
            var prop = type.GetProperty("IsTransitionInProgress", BindingFlags.Public | BindingFlags.Static);
            var deadline = Time.realtimeSinceStartup + 30f;
            while ((bool)prop.GetValue(null) && Time.realtimeSinceStartup < deadline) yield return null;
            Assert.That((bool)prop.GetValue(null), Is.False, "等待场景切换完成后再继续验收");
        }

        [UnityTest]
        public IEnumerator RoomBotSettingsDialog_AddEditAdvancedSwapOnlineAndRemoveViaRealClicks()
        {
            AssertIsolationArguments();
            var fixture = new GameplayPageAcceptanceFixture();
            yield return SceneManager.LoadSceneAsync("StartScene");
            yield return null;
            yield return fixture.Resolution(new Vector2Int(1920, 1080));

            var controller = GameplayPageAcceptanceFixture.Active("StartMenuController").Single();
            var view = GameplayPageAcceptanceFixture.Read(controller, "view");
            var roomPanel = (Component)GameplayPageAcceptanceFixture.Read(view, "RoomPanel");

            yield return fixture.Click(GameplayPageAcceptanceFixture.ButtonObject(view, "StartGameButton"), "主菜单创建本地房间");
            yield return Idle(controller);
            Assert.That(roomPanel.gameObject.activeInHierarchy, Is.True);

            var seats = (Array)GameplayPageAcceptanceFixture.Read(roomPanel, "seats");
            for (var i = 0; i < seats.Length; i++)
            {
                var botBtn = (Button)GameplayPageAcceptanceFixture.Read(seats.GetValue(i), "BotButton");
                var caption = botBtn.GetComponentInChildren<Text>(true)?.text ?? string.Empty;
                Assert.That(caption, Is.EqualTo("添加人机"), $"席位 {i} 添加人机文案不符");
            }

            // 1. 点击席位 1 的“添加人机”按钮
            var seat1BotBtn = GameplayPageAcceptanceFixture.ButtonObject(seats.GetValue(1), "BotButton");
            yield return fixture.Click(seat1BotBtn, "点击席位1添加人机");

            var dialog = (Component)GameplayPageAcceptanceFixture.Read(roomPanel, "botSettingsDialog");
            Assert.That(dialog, Is.Not.Null, "未创建 RoomBotSettingsDialog");
            var dialogPanel = (GameObject)GameplayPageAcceptanceFixture.Read(dialog, "panelRoot");
            Assert.That(dialogPanel.activeInHierarchy, Is.True, "人机设置弹窗未打开");

            var reading = FindNamedChild(dialogPanel.transform, "RoomBotReading");
            Assert.That(reading, Is.Not.Null, "人机设置弹窗缺少克隆滚动区 RoomBotReading");
            var scroll = reading.GetComponent<ScrollRect>();
            Assert.That(scroll, Is.Not.Null);
            Assert.That(scroll.viewport.GetComponent<Mask>(), Is.Not.Null, "ScrollRect.viewport 必须挂载 Mask");

            foreach (var txt in dialogPanel.GetComponentsInChildren<Text>(true))
            {
                Assert.That(txt.text, Does.Not.Contain("蹲坑"), "不得把内部词汇直接展示给玩家");
                Assert.That(txt.text, Does.Not.Contain("红区"), "不得把内部词汇直接展示给玩家");
            }

            yield return fixture.Capture("01-添加人机弹窗默认", dialog);

            // 2. 行动倾向关闭不展示；困难风格在默认标准难度下隐藏，切换困难难度后显示；展开高级设置调整 influence.place
            Assert.That(FindNamedChild(dialogPanel.transform, "BotRouteStyleSection"), Is.Null);
            var relationSection = FindNamedChild(dialogPanel.transform, "BotRelationStyleSection");
            Assert.That(relationSection, Is.Not.Null);
            Assert.That(relationSection.activeSelf, Is.False, "默认标准难度下应隐藏困难风格区");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "Option_hard"), "选择困难难度");
            Assert.That(relationSection.activeSelf, Is.True, "选择困难难度后应显示困难风格区");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "BotAdvancedToggleButton"), "展开高级效果数值设置");

            var effectRow = FindNamedChild(dialogPanel.transform, "EffectRow_influence.place");
            Assert.That(effectRow, Is.Not.Null);
            var plusBtn = FindNamedChild(effectRow.transform, "PlusButton");
            yield return fixture.Click(plusBtn, "增加放置影响力参考权重");
            yield return fixture.Capture("02-高级设置展开", dialog);

            // 3. 确认添加人机
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "RoomSwapAccept"), "确认添加人机");
            yield return Idle(controller);
            Assert.That(dialogPanel.activeInHierarchy, Is.False);

            var room = (RoomState)GameplayPageAcceptanceFixture.Read(roomPanel, "DisplayedRoom");
            Assert.That(room.PlayerCount, Is.EqualTo(2));
            Assert.That(room.SeatSlots[1].Occupant, Is.Not.Null);
            Assert.That(room.SeatSlots[1].Occupant.IsBot, Is.True);
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.DifficultyId, Is.EqualTo("hard"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.RouteStyleId, Is.EqualTo("auto"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.RelationStyleId, Is.EqualTo("balanced"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.EffectValueOverrides["influence.place"], Is.EqualTo(11.0).Within(0.01));
            Assert.That(((Button)GameplayPageAcceptanceFixture.Read(roomPanel, "StartButton")).interactable, Is.True, "1 房主 + 1 人机应可开始");
            Assert.That(((Button)GameplayPageAcceptanceFixture.Read(roomPanel, "NetworkingButton")).interactable, Is.True, "仅 1 真人 + 人机应仍可切换联机");

            var botConfigButtons = (Button[])GameplayPageAcceptanceFixture.Read(roomPanel, "botConfigButtons");
            var configBtn = botConfigButtons[1];
            var removeBtn = (Button)GameplayPageAcceptanceFixture.Read(seats.GetValue(1), "RemoveButton");
            Assert.That(configBtn.gameObject.activeInHierarchy, Is.True);
            Assert.That(removeBtn.gameObject.activeInHierarchy, Is.True);
            var configRect = GameplayPageAcceptanceFixture.ScreenRect((RectTransform)configBtn.transform);
            var removeRect = GameplayPageAcceptanceFixture.ScreenRect((RectTransform)removeBtn.transform);
            Assert.That(configRect.Overlaps(removeRect), Is.False, "人机设置按钮与移除按钮不得重叠");
            yield return fixture.Capture("03-已添加人机1080p", roomPanel);

            yield return fixture.Resolution(new Vector2Int(1280, 720));
            configRect = GameplayPageAcceptanceFixture.ScreenRect((RectTransform)configBtn.transform);
            removeRect = GameplayPageAcceptanceFixture.ScreenRect((RectTransform)removeBtn.transform);
            Assert.That(configRect.Overlaps(removeRect), Is.False, "720p 下人机设置按钮与移除按钮不得重叠");
            yield return fixture.Capture("04-已添加人机720p", roomPanel);
            yield return fixture.Resolution(new Vector2Int(1920, 1080));

            // 4. 点击“人机设置”编辑并全部恢复默认 + 修改难度
            yield return fixture.Click(configBtn.gameObject, "打开人机编辑弹窗");
            Assert.That(dialogPanel.activeInHierarchy, Is.True);
            Assert.That(FindNamedChild(dialogPanel.transform, "BotRelationStyleSection").activeSelf, Is.True);
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "Option_easy"), "切换简单难度");
            Assert.That(FindNamedChild(dialogPanel.transform, "BotRelationStyleSection").activeSelf, Is.False);
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "BotResetAllEffectsButton"), "全部恢复默认数值");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "RoomSwapAccept"), "保存人机设置");
            yield return Idle(controller);

            room = (RoomState)GameplayPageAcceptanceFixture.Read(roomPanel, "DisplayedRoom");
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.DifficultyId, Is.EqualTo("easy"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.RouteStyleId, Is.EqualTo("auto"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.RelationStyleId, Is.EqualTo("balanced"));
            Assert.That(room.SeatSlots[1].Occupant.BotProfile.EffectValueOverrides, Is.Empty);

            // 5. 房主直接与人机换位
            var swapBtn = GameplayPageAcceptanceFixture.ButtonObject(seats.GetValue(0), "SwapButton");
            yield return fixture.Click(swapBtn, "打开换座弹窗");
            var swapTargets = (Button[])GameplayPageAcceptanceFixture.Read(roomPanel, "swapTargets");
            yield return fixture.Click(swapTargets[1].gameObject, "房主直接与席位1人机换位");
            yield return Idle(controller);
            var swapClose = (Button)GameplayPageAcceptanceFixture.Read(roomPanel, "swapCloseButton");
            if (swapClose.gameObject.activeInHierarchy)
            {
                yield return fixture.Click(swapClose.gameObject, "关闭换座弹窗");
            }

            room = (RoomState)GameplayPageAcceptanceFixture.Read(roomPanel, "DisplayedRoom");
            Assert.That(room.SeatSlots[1].Occupant.PlayerId, Is.EqualTo(room.HostPlayerId));
            Assert.That(room.SeatSlots[0].Occupant.IsBot, Is.True);

            // 6. 移除换到席位 0 的人机
            var removeSeat0Btn = GameplayPageAcceptanceFixture.ButtonObject(seats.GetValue(0), "RemoveButton");
            yield return fixture.Click(removeSeat0Btn, "移除人机");
            yield return Idle(controller);

            room = (RoomState)GameplayPageAcceptanceFixture.Read(roomPanel, "DisplayedRoom");
            Assert.That(room.PlayerCount, Is.EqualTo(1));
            Assert.That(((Button)GameplayPageAcceptanceFixture.Read(roomPanel, "StartButton")).interactable, Is.False);
            GameplayPageAcceptanceFixture.Call(controller, "HideRoomPanel");
        }

        [UnityTest]
        public IEnumerator RoomWithBots_StartsGameplayAndBotDriverExecutesWithoutStealingHumanViewer()
        {
            AssertIsolationArguments();
            var fixture = new GameplayPageAcceptanceFixture();
            yield return SceneManager.LoadSceneAsync("StartScene");
            yield return null;
            yield return fixture.Resolution(new Vector2Int(1920, 1080));

            var controller = GameplayPageAcceptanceFixture.Active("StartMenuController").Single();
            var view = GameplayPageAcceptanceFixture.Read(controller, "view");
            var roomPanel = (Component)GameplayPageAcceptanceFixture.Read(view, "RoomPanel");

            yield return fixture.Click(GameplayPageAcceptanceFixture.ButtonObject(view, "StartGameButton"), "主菜单创建本地房间");
            yield return Idle(controller);

            var seats = (Array)GameplayPageAcceptanceFixture.Read(roomPanel, "seats");
            // 席位 1 添加默认人机（auto）
            yield return fixture.Click(GameplayPageAcceptanceFixture.ButtonObject(seats.GetValue(1), "BotButton"), "添加席位1人机");
            var dialog = (Component)GameplayPageAcceptanceFixture.Read(roomPanel, "botSettingsDialog");
            var dialogPanel = (GameObject)GameplayPageAcceptanceFixture.Read(dialog, "panelRoot");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "RoomSwapAccept"), "确认添加席位1默认人机");
            yield return Idle(controller);

            // 席位 2 添加人机并调整 influence.move
            yield return fixture.Click(GameplayPageAcceptanceFixture.ButtonObject(seats.GetValue(2), "BotButton"), "添加席位2人机");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "BotAdvancedToggleButton"), "席位2展开高级设置");
            var moveRow = FindNamedChild(dialogPanel.transform, "EffectRow_influence.move");
            yield return fixture.Click(FindNamedChild(moveRow.transform, "PlusButton"), "调整调度影响力估值");
            yield return fixture.Click(FindNamedChild(dialogPanel.transform, "RoomSwapAccept"), "确认添加席位2人机");
            yield return Idle(controller);

            var room = (RoomState)GameplayPageAcceptanceFixture.Read(roomPanel, "DisplayedRoom");
            Assert.That(room.PlayerCount, Is.EqualTo(3));
            var humanPlayerId = room.HostPlayerId;
            var botIds = room.Seats.Where(s => s.IsBot).Select(s => s.PlayerId).ToHashSet();
            Assert.That(botIds.Count, Is.EqualTo(2));

            // 真实点击开始游戏进入对局场景
            yield return fixture.Click(GameplayPageAcceptanceFixture.ButtonObject(roomPanel, "StartButton"), "带人机开始游戏");
            yield return GameplayPageAcceptanceFixture.Wait(
                () => GameplayPageAcceptanceFixture.Active("MobileCityInteractionController").Length == 1,
                "未进入局内主控制器场景",
                45f);
            yield return WaitForTransition();

            var gameplay = GameplayPageAcceptanceFixture.Active("MobileCityInteractionController").Single();
            yield return GameplayPageAcceptanceFixture.Wait(
                () => (bool)GameplayPageAcceptanceFixture.Read(gameplay, "IsStartupInitialized"),
                "局内启动初始化未完成",
                20f);

            var session = (GameSession)GameplayPageAcceptanceFixture.Read(gameplay, "session");
            var botDriver = GameplayPageAcceptanceFixture.Read(gameplay, "botDriver");
            Assert.That(botDriver, Is.Not.Null, "未初始化 GameplayBotDriver");
            Assert.That((bool)GameplayPageAcceptanceFixture.Read(botDriver, "IsEnabled"), Is.True, "GameplayBotDriver 未启用");
            Assert.That((int)GameplayPageAcceptanceFixture.Read(botDriver, "BotCount"), Is.EqualTo(2));
            Assert.That(session.State.Players.Count, Is.EqualTo(3));

            var botController = GameplayPageAcceptanceFixture.Read(botDriver, "BotController");
            var coordinator = GameplayPageAcceptanceFixture.Read(botController, "Coordinator");
            var runtimeSeats = (System.Collections.IDictionary)GameplayPageAcceptanceFixture.Read(coordinator, "Seats");

            int TotalBotSubmitted()
            {
                var total = 0;
                foreach (DictionaryEntry entry in runtimeSeats)
                {
                    total += (int)GameplayPageAcceptanceFixture.Read(entry.Value, "SubmittedCommands");
                }
                return total;
            }

            // 推进开局（最多约 20 秒）：人类轮到必答请求则通过正式 Submit 应答，人机完全靠 GameplayBotDriver 在 Update 中自主提交
            var deadline = Time.realtimeSinceStartup + 20f;
            while (Time.realtimeSinceStartup < deadline && (TotalBotSubmitted() < 2 || session.State.Round == 1 && session.State.Phase == GamePhase.Entrance))
            {
                var localViewer = (int)GameplayPageAcceptanceFixture.Read(gameplay, "localPlayerId");
                Assert.That(botIds.Contains(localViewer), Is.False, $"本地视角不得切到人机玩家 {localViewer}");
                Assert.That(localViewer, Is.EqualTo(humanPlayerId));

                var req = session.State.EffectRuntime?.InteractionRequests?.FirstOrDefault(
                    r => r != null && r.Status == "open" && !r.IsInternalMainlineInteraction() && !botIds.Contains(r.AnsweringPlayerId));
                if (req != null && req.CandidateIds.Count > 0)
                {
                    var cmd = new GameCommand
                    {
                        CommandId = Guid.NewGuid().ToString("N"),
                        Kind = GameCommandKind.AnswerInteraction,
                        PlayerId = req.AnsweringPlayerId
                    };
                    cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = req.GetStableInteractionId();
                    cmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = req.StateRevision.ToString();
                    cmd.OptionIds.AddRange(req.CandidateIds.Take(Math.Max(1, req.MinSelections)));
                    var result = session.Submit(cmd);
                    Assert.That(result.Succeeded, Is.True, result.Validation?.Reason);
                    GameplayPageAcceptanceFixture.Call(gameplay, "SynchronizeInteractionFromState");
                }

                yield return null;
            }

            Assert.That(TotalBotSubmitted(), Is.GreaterThanOrEqualTo(2), "人机未能在局内自动推进指令");
            Assert.That(botIds.Contains((int)GameplayPageAcceptanceFixture.Read(gameplay, "localPlayerId")), Is.False);
            yield return fixture.Capture("05-带人机对局画面", gameplay);

            var launchType = HotseatUiInputDriver.RuntimeType("YC.Presentation.GameLaunchContext");
            launchType.GetMethod("ReturnToStartScene", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { "StartScene" });
            yield return WaitForTransition();
        }
    }
}
