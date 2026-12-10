using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.State;

namespace YC.Infrastructure.Lua
{
    /// <summary>
    /// 结构化估值预览目录（valuationPreview.v1）：
    /// 1. 装配内容 JSON 中显式声明的 valuationPreviews（纯配置静态摘要/分支或指定 Lua 纯查询入口）。
    /// 2. 自动发现脚本内可选的 PreviewValuation(ctx) 纯查询入口，绑定到对应能力、处理器、设施、事件及完成回调身份。
    /// 全过程仅注册纯只读查询提供者，不修改任何权威规则执行链或状态。
    /// </summary>
    public static class ValuationPreviewLuaCatalog
    {
        public const string DefaultEntryPoint = "PreviewValuation";
        private static readonly Regex DefaultEntryRegex = new Regex(
            @"(?:^|[\s;])function\s+PreviewValuation\s*\(|(?:^|[\s;.])PreviewValuation\s*=",
            RegexOptions.Compiled);

        private static bool ContainsDefaultPreviewEntry(string src)
        {
            if (string.IsNullOrEmpty(src) || src.IndexOf("PreviewValuation", StringComparison.Ordinal) < 0)
                return false;
            var lines = src.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int commentIdx = line.IndexOf("--", StringComparison.Ordinal);
                if (commentIdx >= 0) line = line.Substring(0, commentIdx);
                if (line.IndexOf("PreviewValuation", StringComparison.Ordinal) >= 0 && DefaultEntryRegex.IsMatch(line))
                    return true;
            }
            return false;
        }

        public static void Register(EffectRegistry registry, ExternalContentPack pack)
        {
            if (registry == null || pack == null) return;

            var compiler = new LuaEffectSpecCompiler(presentationPack: pack);
            var dispatcher = new LuaEffectEventDispatcher(registry, compiler: compiler);
            var previewScriptCache = new Dictionary<string, bool>(StringComparer.Ordinal);

            bool HasDefaultPreviewEntry(string scriptPath)
            {
                if (string.IsNullOrEmpty(scriptPath)) return false;
                if (previewScriptCache.TryGetValue(scriptPath, out bool cached)) return cached;
                bool found = false;
                if (pack.Scripts != null && pack.Scripts.TryGetValue(scriptPath, out string src) && !string.IsNullOrEmpty(src))
                {
                    found = ContainsDefaultPreviewEntry(src);
                }
                previewScriptCache[scriptPath] = found;
                return found;
            }

            ValuationPreviewProvider BuildLuaProvider(
                ExternalContentDefinition content,
                string abilityId,
                string scriptPath,
                string version,
                string entryPoint)
            {
                string source = pack.GetScript(scriptPath);
                string hash = LuaContentHasher.ComputeSha256(source);
                string entryId = pack.GetScriptEntryId(scriptPath);
                string defId = content.DefinitionId ?? string.Empty;
                string effVersion = string.IsNullOrEmpty(version) ? (content.Version ?? "1.0.0") : version;
                string effEntry = string.IsNullOrEmpty(entryPoint) ? DefaultEntryPoint : entryPoint;

                var scriptDef = new LuaScriptDefinition(defId, abilityId, "vp:" + abilityId, effVersion, source, hash, entryId);
                var handlerDef = new LuaHandlerDefinition(
                    "valuation-preview:" + abilityId,
                    "ValuationPreview",
                    string.Empty,
                    scriptDef,
                    EffectHandlerRole.Observer,
                    contentInstanceId: defId,
                    abilityId: abilityId,
                    allowOtherPlayerReads: true,
                    responseKind: "valuationPreview");

                return (ValuationPreviewQueryContext ctx, out ValuationPreviewNode node) =>
                    dispatcher.TryInvokeValuationPreview(handlerDef, effEntry, ctx, out node);
            }

            // 第一遍：自动发现 Lua 脚本中的 PreviewValuation(ctx) 入口（低优先级，可被配置显式覆盖）
            foreach (var content in pack.ActiveDefinitions)
            {
                if (content == null) continue;

                // A. content.Abilities（角色技能、企业技能、事件、企业家能力等）
                if (content.Abilities != null)
                {
                    foreach (var ab in content.Abilities)
                    {
                        if (ab == null || string.IsNullOrEmpty(ab.Script) || !HasDefaultPreviewEntry(ab.Script)) continue;
                        var provider = BuildLuaProvider(content, ab.AbilityId, ab.Script, ab.Version, DefaultEntryPoint);
                        if (!string.IsNullOrEmpty(ab.AbilityId))
                            registry.RegisterValuationPreview(ab.AbilityId, provider, overwrite: false);
                        if (!string.IsNullOrEmpty(ab.SubscriptionId))
                            registry.RegisterValuationPreview(ab.SubscriptionId, provider, overwrite: false);
                        if (!string.IsNullOrEmpty(ab.CompletionHandlerId))
                            registry.RegisterValuationPreview(ab.CompletionHandlerId, provider, overwrite: false);
                    }
                }

                // B. content.AbilityHandlers & AbilitySources
                if (content.AbilityHandlers != null)
                {
                    foreach (var h in content.AbilityHandlers)
                    {
                        if (h == null || string.IsNullOrEmpty(h.Script) || !HasDefaultPreviewEntry(h.Script)) continue;
                        var owningSources = content.AbilitySources?
                            .Where(s => s != null &&
                                (string.Equals(s.HandlerRef, h.HandlerId, StringComparison.Ordinal) ||
                                 (s.Actions != null && s.Actions.Any(a => a != null && string.Equals(a.BodyHandlerRef, h.HandlerId, StringComparison.Ordinal)))))
                            .ToList();
                        string defaultAbilityId = owningSources != null && owningSources.Count > 0
                            ? owningSources[0].AbilityId
                            : h.HandlerId;
                        var defaultProvider = BuildLuaProvider(content, defaultAbilityId, h.Script, h.Version, DefaultEntryPoint);
                        if (!string.IsNullOrEmpty(h.HandlerId))
                            registry.RegisterValuationPreview(h.HandlerId, defaultProvider, overwrite: false);
                        if (!string.IsNullOrEmpty(h.CompletionHandlerId))
                            registry.RegisterValuationPreview(h.CompletionHandlerId, defaultProvider, overwrite: false);
                        if (owningSources != null)
                        {
                            foreach (var owningSource in owningSources)
                            {
                                var srcProvider = string.Equals(owningSource.AbilityId, defaultAbilityId, StringComparison.Ordinal)
                                    ? defaultProvider
                                    : BuildLuaProvider(content, owningSource.AbilityId, h.Script, h.Version, DefaultEntryPoint);
                                if (!string.IsNullOrEmpty(owningSource.AbilityId))
                                    registry.RegisterValuationPreview(owningSource.AbilityId, srcProvider, overwrite: false);
                                if (owningSource.Actions != null)
                                {
                                    foreach (var act in owningSource.Actions)
                                    {
                                        if (act != null && !string.IsNullOrEmpty(act.ActionId) &&
                                            string.Equals(act.BodyHandlerRef, h.HandlerId, StringComparison.Ordinal))
                                        {
                                            registry.RegisterValuationPreview(act.ActionId, srcProvider, overwrite: false);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // C. 城市样式与设施 effectScript（声明在 data.effectScript）
                string effectScript = (string)content.Data?["effectScript"];
                if (!string.IsNullOrEmpty(effectScript) && HasDefaultPreviewEntry(effectScript))
                {
                    string luaAbility = (string)content.Data["luaAbilityId"] ?? string.Empty;
                    string luaSub = (string)content.Data["luaSubscriptionId"] ?? string.Empty;
                    string luaComp = (string)content.Data["luaCompletionHandlerId"] ?? (string)content.Data["completionHandlerId"] ?? string.Empty;
                    string luaVer = (string)content.Data["luaVersion"] ?? content.Version;
                    string specAct = (string)content.Data["specialActionId"] ?? string.Empty;
                    string effectId = (string)content.Data["effectId"] ?? string.Empty;
                    string facilityAbility = content.ContentType == "facility" && !string.IsNullOrEmpty(effectId)
                        ? "facility.entry." + effectId
                        : string.Empty;
                    string facilitySource = content.ContentType == "facility" && !string.IsNullOrEmpty(effectId)
                        ? "content.facility." + effectId
                        : string.Empty;
                    string effectiveAbility = !string.IsNullOrEmpty(luaAbility)
                        ? luaAbility
                        : (!string.IsNullOrEmpty(facilityAbility) ? facilityAbility : content.DefinitionId);
                    var provider = BuildLuaProvider(content, effectiveAbility, effectScript, luaVer, DefaultEntryPoint);
                    foreach (string key in new[] { effectiveAbility, luaSub, luaComp, specAct, facilityAbility, facilitySource, content.DefinitionId })
                    {
                        if (!string.IsNullOrEmpty(key))
                            registry.RegisterValuationPreview(key, provider, overwrite: false);
                    }
                }

                // D. 事件牌选项脚本与立即结算脚本（data.choices[*].script / data.immediateResolve.script）
                if (content.ContentType == "event" && content.Data != null)
                {
                    string ownerPackId = pack.GetDefinitionSourcePackId(content.DefinitionId);
                    string cardId = pack.UseDefinitionIds || string.IsNullOrEmpty(content.RuntimeId)
                        ? content.DefinitionId
                        : content.RuntimeId;
                    if (content.Data["choices"] is JArray choices)
                    {
                        foreach (var choiceObj in choices.OfType<JObject>())
                        {
                            string choiceScript = (string)choiceObj["script"] ?? string.Empty;
                            if (string.IsNullOrEmpty(choiceScript) || !HasDefaultPreviewEntry(choiceScript)) continue;
                            string choiceId = (string)choiceObj["choiceId"] ?? string.Empty;
                            string choiceVer = (string)choiceObj["version"] ?? content.Version;
                            string choiceComp = (string)choiceObj["completionHandlerId"] ?? string.Empty;
                            string choiceAbility = !string.IsNullOrEmpty(choiceComp)
                                ? EventCardLuaCatalog.CompletionAbilityId(pack, content, choiceComp)
                                : StableIdFactory.Create("event-choice-ability", ownerPackId, content.DefinitionId, choiceId);
                            string routeKey = !string.IsNullOrEmpty(choiceId)
                                ? EventCardOptionIdFactory.CreateChoice(cardId, choiceId)
                                : string.Empty;
                            var provider = BuildLuaProvider(content, choiceAbility, choiceScript, choiceVer, DefaultEntryPoint);
                            foreach (string key in new[] { choiceComp, choiceAbility, routeKey })
                            {
                                if (!string.IsNullOrEmpty(key))
                                    registry.RegisterValuationPreview(key, provider, overwrite: false);
                            }
                        }
                    }
                    if (content.Data["immediateResolve"] is JObject immediate)
                    {
                        string immScript = (string)immediate["script"] ?? string.Empty;
                        if (!string.IsNullOrEmpty(immScript) && HasDefaultPreviewEntry(immScript))
                        {
                            string immVer = (string)immediate["version"] ?? content.Version;
                            string immAbility = StableIdFactory.Create("event-choice-ability", ownerPackId, content.DefinitionId, string.Empty);
                            string immRoute = StableIdFactory.Create("event-choice-immediate", cardId);
                            var provider = BuildLuaProvider(content, immAbility, immScript, immVer, DefaultEntryPoint);
                            foreach (string key in new[] { immAbility, immRoute, content.DefinitionId })
                            {
                                if (!string.IsNullOrEmpty(key))
                                    registry.RegisterValuationPreview(key, provider, overwrite: false);
                            }
                        }
                    }
                }
            }

            // 第二遍：显式配置声明的 valuationPreviews（覆盖自动发现，支持静态配置与自定义入口）
            foreach (var content in pack.ActiveDefinitions)
            {
                if (content?.ValuationPreviews == null || content.ValuationPreviews.Count == 0) continue;
                foreach (var vp in content.ValuationPreviews)
                {
                    if (vp == null || string.IsNullOrWhiteSpace(vp.TargetId)) continue;
                    if (vp.HasLuaBinding)
                    {
                        var provider = BuildLuaProvider(content, vp.TargetId, vp.Script, content.Version, vp.EntryPoint);
                        registry.RegisterValuationPreview(vp.TargetId, provider, overwrite: true);
                    }
                    else
                    {
                        var staticNode = vp.ToStaticNode();
                        if (staticNode != null && staticNode.TryValidate(out _))
                        {
                            var captured = staticNode;
                            registry.RegisterValuationPreview(vp.TargetId, (ValuationPreviewQueryContext _, out ValuationPreviewNode node) =>
                            {
                                node = captured;
                                return true;
                            }, overwrite: true);
                        }
                    }
                }
            }
        }
    }
}
