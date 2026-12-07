using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using YC.AI.Contracts;

namespace YC.AI.Valuation
{
    public sealed class LuaHashValidationIssue
    {
        public string ContentId = string.Empty;
        public string ScriptRelativePath = string.Empty;
        public string ExpectedSha256 = string.Empty;
        public string ActualSha256 = string.Empty;
        public string Reason = string.Empty;
    }

    /// <summary>
    /// 复杂 Lua 卡牌/企业家能力补充估值摘要注册表：
    /// 强制绑定 Lua 脚本相对路径与 SHA-256 哈希；脚本变更但摘要未更新时由校验直接报错防漂移。
    /// </summary>
    public static class LuaCardValuationRegistry
    {
        public static List<LuaScriptSummaryBinding> BuildBuiltinBindings()
        {
            var bindings = new List<LuaScriptSummaryBinding>();

            void Add(string contentId, string relPath, string sha256, Action<CandidateEffectSummary> fill)
            {
                var summary = new CandidateEffectSummary
                {
                    SourceDefinitionId = contentId,
                    SourceCategory = "lua_script_summary",
                    CoverageLevel = ValuationCoverageLevel.Full
                };
                fill(summary);
                bindings.Add(new LuaScriptSummaryBinding
                {
                    ContentId = contentId,
                    ScriptRelativePath = relPath,
                    ExpectedSha256 = sha256,
                    Version = "1.0.0",
                    StaticSummary = summary
                });
            }

            Add("entrepreneur.M13.urbanization", "lua/entrepreneurs/martin_ability.lua",
                "dfea9023a6068bd85faf4b1280e5e6d4980bacd1df0cb45887711eb0a9079fab",
                s => { s.SelfDelta.PlaceInfluenceCount = 1; s.SelfDelta.GoldVoucher = 2; });

            Add("infected.character.lin.strategy", "lua/characters/infected.character.lin.strategy.lua",
                "eff75fbe8ad2048f577f060e8f4a99e00422d534f0fc17bf890a8b0ef79010f9",
                s => { s.IsExchange = true; s.SelfDelta.GoldVoucher = -130; s.SelfDelta.PureOriginium = 10; });

            Add("elysium.strategy", "lua/characters/elysium.strategy.lua",
                "65bbe46261b1997a37b3c8360885a78dbb83062a2df4f82ea8060e5e57ab8475",
                s => { s.SelfDelta.GoldVoucher = 4; });

            Add("liskarm.strategy", "lua/characters/liskarm.strategy.lua",
                "b53656f375170e051e3c7d1cef742e1761602024753eef34118befeb0b4983a8",
                s => { s.SelfDelta.PlaceInfluenceCount = 2; s.SelfDelta.DelayedRemoveOwnInfluenceCount = 1; });

            Add("facility.replace_one_influence", "lua/facilities/replace_one_influence.lua",
                "21ffccd07c341afb582dff1f53ce08f837e2d6e54e5d72095a82e3ea3ecd9b79",
                s => { s.SelfDelta.ReplaceInfluenceCount = 1; });

            Add("facility.deploy_two", "lua/facilities/deploy_two.lua",
                "0f96af037bc31e5a4ba19f01fd2333d29e350b2b39047031ed8c39a07ce9bd77",
                s => { s.SelfDelta.PlaceInfluenceCount = 2; });

            // 企业扩/感染者扩核心纯 Lua 角色通用效果摘要（全部走公共 AssetDelta + ValueProfile 动态计价，SHA-256 强校验防漂移）
            Add("mlynar.strategy", "lua/characters/mlynar.strategy.lua",
                "a207078d6861c7da757a7f6bea18a7b6485c878ff6c2d7685700e1c76f9e8296",
                s => { s.SelfDelta.EnterpriseUpgradeCount = 1; s.SelfDelta.EnterpriseSpecialCount = 1; s.MechanismScoreBonus = -2.0; });

            Add("mlynar.tactic", "lua/characters/mlynar.tactic.lua",
                "7cac1fa34db4c6e688aea4dbef4681815b273cadf2b4f93b2a56afe2ac22f7d6",
                s => { s.SelfDelta.EnterpriseUpgradeCount = 1; s.SelfDelta.Originium = 1; s.SelfDelta.OriginiumShard = 1; s.SelfDelta.Iron = 1; });

            Add("mountain.strategy", "lua/characters/mountain.strategy.lua",
                "d8393ce0a2a1624f47b0c5534cbaa08fad4f46867b0b1a0b22c289853ec17334",
                s => { s.SelfDelta.Score = 1; s.SelfDelta.PlaceInfluenceCount = 1; });

            Add("mountain.tactic", "lua/characters/mountain.tactic.lua",
                "aaeb8ecf82b9a6df186fbcffeaab70dc367f2a63a35097ee39bd5f6aa252a4dc",
                s => { s.SelfDelta.GoldVoucher = -2; s.SelfDelta.EnterpriseUpgradeCount = 1; s.SelfDelta.EnterpriseSpecialCount = 1; });

            Add("infected.character.amiya.strategy", "lua/characters/infected.character.amiya.strategy.lua",
                "27fe504aea372bd1628511a8c1a866e67ce842aee6b0944c4540f2e7e8a8f741",
                s => { s.MechanismScoreBonus = 18.0; });

            Add("infected.character.amiya.tactic", "lua/characters/infected.character.amiya.tactic.lua",
                "4454e9b50d204c4a320e68d375f80f59c856254c66971bbef9ff0e6ebb0d2bfe",
                s => { s.MechanismScoreBonus = 16.0; });

            Add("operator.kaltsit.strategy", "lua/characters/operator.kaltsit.strategy.lua",
                "834ae59814f263b4442f1e2b2fc6c58bf9030bf958fe79c542d254c2660a19ca",
                s => { s.SelfDelta.EnterpriseUpgradeCount = 2; s.SelfDelta.Score = 1; });

            Add("operator.kaltsit.tactic", "lua/characters/operator.kaltsit.tactic.lua",
                "31b77e7c81e33ef2529027323fd6ac449f3797f9a6ccd5007dcaf90026788600",
                s => { s.SelfDelta.EnterpriseSpecialCount = 2; });

            return bindings;
        }

        public static List<LuaHashValidationIssue> ValidateScriptHashes(
            IReadOnlyList<LuaScriptSummaryBinding> bindings,
            string contentRoot)
        {
            var issues = new List<LuaHashValidationIssue>();
            if (bindings == null) return issues;
            if (string.IsNullOrWhiteSpace(contentRoot) || !Directory.Exists(contentRoot))
            {
                issues.Add(new LuaHashValidationIssue { Reason = "content_root_missing" });
                return issues;
            }

            foreach (var b in bindings)
            {
                if (b == null) continue;
                string fullPath = Path.Combine(contentRoot, b.ScriptRelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    issues.Add(new LuaHashValidationIssue
                    {
                        ContentId = b.ContentId,
                        ScriptRelativePath = b.ScriptRelativePath,
                        ExpectedSha256 = b.ExpectedSha256,
                        Reason = "script_file_missing"
                    });
                    continue;
                }

                string actual = ComputeFileSha256(fullPath);
                if (!string.Equals(actual, b.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new LuaHashValidationIssue
                    {
                        ContentId = b.ContentId,
                        ScriptRelativePath = b.ScriptRelativePath,
                        ExpectedSha256 = b.ExpectedSha256,
                        ActualSha256 = actual,
                        Reason = "lua_script_hash_mismatch"
                    });
                }
            }
            return issues;
        }

        public static string ComputeFileSha256(string filePath)
        {
            using var sha = SHA256.Create();
            string text = File.ReadAllText(filePath, System.Text.Encoding.UTF8);
            if (text.Length > 0 && text[0] == '\ufeff') text = text.Substring(1);
            string canonical = text.Replace("\r\n", "\n");
            byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(canonical));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
