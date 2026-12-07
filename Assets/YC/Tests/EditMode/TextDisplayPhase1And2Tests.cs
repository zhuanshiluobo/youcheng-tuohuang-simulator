using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using YC.Application.Presentation;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode
{
    public sealed class TextDisplayPhase1And2Tests
    {
        [Test]
        public void CorePresentationCatalog_PrecompilesCleanlyWithSchemaV2AndPureAltTexts()
        {
            var pack = ExternalContentPack.Load(Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core"));
            Assert.That(pack.Presentation, Is.Not.Null);
            var resolver = new GameplayTextResolver(pack.Presentation);
            Assert.DoesNotThrow(() => resolver.Precompile());
            Assert.That(resolver.CompiledTemplateCount, Is.GreaterThan(550));

            Assert.That(pack.Presentation.TryGetTemplate("core:resource.originium_shard.alt", out var shardAlt), Is.True);
            Assert.That(shardAlt.Template, Is.EqualTo("源石"));
            Assert.That(pack.Presentation.TryGetTemplate("core:resource.score.value_alt", out var scoreAlt), Is.True);
            Assert.That(scoreAlt.Template, Is.EqualTo("{value}分"));

            foreach (var iconId in new[] { "core:settlement.marker_redeem", "core:settlement.reputation_score", "core:settlement.tactical_dispatch" })
            {
                Assert.That(pack.Presentation.TryGetIcon(iconId, out var icon), Is.True, iconId);
                Assert.That(pack.Presentation.TryGetTemplate(icon.AltText.Key, out var alt), Is.True, icon.AltText.Key);
                Assert.That(alt.Template, Does.Not.Contain("[icon:"), iconId + " altText 不得嵌套图标");
            }
        }

        [Test]
        public void GameplayTextStyle_SpecialWordUsesBoldAndBlocksFallbackHostPollution()
        {
            var styleType = Type.GetType("YC.Presentation.GameplayTextStyle, Assembly-CSharp", true);
            var style = AssetDatabase.LoadAssetAtPath("Assets/YC/Presentation/Text/Content/GameplayTextStyle.asset", styleType);
            Assert.That(style, Is.Not.Null);
            var roles = styleType.GetProperty("FontRoles").GetValue(style);
            var regular = (Font)roles.GetType().GetProperty("Regular").GetValue(roles);
            var emphasis = (Font)roles.GetType().GetProperty("Emphasis").GetValue(roles);
            var specialWord = (Font)roles.GetType().GetProperty("SpecialWord").GetValue(roles);
            var fallback = (Font)roles.GetType().GetProperty("MissingGlyphFallback").GetValue(roles);

            Assert.That(specialWord, Is.SameAs(emphasis), "策略/计谋应统一使用规范粗体 HanYiCuHeiJian-1");

            var tryResolve = styleType.GetMethod("TryResolveFont");
            var argsSpecial = new object[] { new GameplayTextRunStyle("SpecialWord", "Inherit"), regular, null };
            Assert.That((bool)tryResolve.Invoke(style, argsSpecial), Is.True);
            Assert.That(argsSpecial[2], Is.SameAs(emphasis));

            var argsPolluted = new object[] { new GameplayTextRunStyle("Regular", "Inherit"), fallback, null };
            Assert.That((bool)tryResolve.Invoke(style, argsPolluted), Is.True);
            Assert.That(argsPolluted[2], Is.SameAs(regular), "宿主误绑 MissingGlyphFallback 时不得反向污染正文");
        }

        [Test]
        public void SharedCatalogs_UnifyPlayerNamesPhasesAndSanitizeErrors()
        {
            Assert.That(PlayerDisplayNameResolver.FormatDefault(1), Is.EqualTo("玩家1"));
            Assert.That(PlayerDisplayNameResolver.Resolve(new PlayerState { PlayerId = 2, Name = "" }), Is.EqualTo("玩家2"));
            Assert.That(PlayerDisplayNameResolver.Resolve(new PlayerState { PlayerId = 2, Name = " 博士 " }), Is.EqualTo("博士"));

            Assert.That(PhaseDisplayCatalog.GetPhaseName(GamePhase.CharacterCover), Is.EqualTo("盖放角色牌"));
            Assert.That(PhaseDisplayCatalog.GetPhaseName(GamePhase.FinalScoring), Is.EqualTo("最终计分"));
            Assert.That(PhaseDisplayCatalog.GetExpansionName("diy.custom", id => id == "diy.custom" ? "自定义扩展" : null), Is.EqualTo("自定义扩展"));

            Assert.That(LocalizedErrorCatalog.ResolveInfluenceFailure("InsufficientSupply"), Is.EqualTo("玩家供应区剩余标记不足。"));
            Assert.That(LocalizedErrorCatalog.ResolveRoomReason("Room is full."), Is.EqualTo("房间人数已满。"));
            Assert.That(LocalizedErrorCatalog.ResolveDomainReason("preparation_framework_missing"), Does.Contain("对局准备流程"));
            Assert.That(LocalizedErrorCatalog.FormatExceptionForPlayer("加入房间失败", new InvalidOperationException("k_EResultFail")), Does.Not.Contain("k_EResult"));
        }
    }
}
