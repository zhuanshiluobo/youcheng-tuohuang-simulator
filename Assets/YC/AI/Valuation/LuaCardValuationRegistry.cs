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
                s => { s.SelfDelta.PlaceInfluenceCount = 2; });

            Add("facility.replace_one_influence", "lua/facilities/replace_one_influence.lua",
                "21ffccd07c341afb582dff1f53ce08f837e2d6e54e5d72095a82e3ea3ecd9b79",
                s => { s.SelfDelta.ReplaceInfluenceCount = 1; });

            Add("facility.deploy_two", "lua/facilities/deploy_two.lua",
                "0f96af037bc31e5a4ba19f01fd2333d29e350b2b39047031ed8c39a07ce9bd77",
                s => { s.SelfDelta.PlaceInfluenceCount = 2; });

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
