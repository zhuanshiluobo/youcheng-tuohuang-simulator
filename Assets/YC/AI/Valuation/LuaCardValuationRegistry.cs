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
                "136fdd9f2fb24a83d253294655f8657506bcf4f1cfda54aca8abd861419662a8",
                s => { s.IsExchange = true; s.SelfDelta.GoldVoucher = -130; s.SelfDelta.PureOriginium = 10; });

            Add("operator.elysium.strategy", "lua/characters/elysium.strategy.lua",
                "3a56df7d66ab286b0e8131203dd48379746499b817eeea843938001c2ece37f6",
                s => { s.SelfDelta.GoldVoucher = 4; });

            Add("operator.liskarm.strategy", "lua/characters/liskarm.strategy.lua",
                "c79e38ab06112be3f2604b7bd82d26c1e7d906ba9ecdcbb41aa7880ae5d69733",
                s => { s.SelfDelta.PlaceInfluenceCount = 2; });

            Add("facility.replace_one_influence", "lua/facilities/replace_one_influence.lua",
                "044aad99b4ee47aff2f11b1cd9cf69769e85a7dc961bd20cab1902d436a2c711",
                s => { s.SelfDelta.ReplaceInfluenceCount = 1; });

            Add("facility.deploy_two", "lua/facilities/deploy_two.lua",
                "cb0701ea4b2a1a9e3ab8b64244a9687cb0c1c0d9a4d61ad624db4d44d3d12047",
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
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
