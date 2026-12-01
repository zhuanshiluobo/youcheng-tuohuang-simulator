using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using YC.AI.Contracts;

namespace YC.AI.Diagnostics
{
    /// <summary>
    /// 决策轨迹记录器：记录决策拆分与估值覆盖诊断，支持导出 JSONL。
    /// </summary>
    public sealed class BotTraceRecorder
    {
        private readonly List<BotDecision> decisions = new List<BotDecision>();
        public IReadOnlyList<BotDecision> Decisions => decisions;

        public void Record(BotDecision decision)
        {
            if (decision != null) decisions.Add(decision);
        }

        public void Clear() => decisions.Clear();

        public void WriteJsonLines(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentNullException(nameof(filePath));
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var writer = new StreamWriter(filePath, false, new UTF8Encoding(false));
            foreach (var d in decisions)
            {
                writer.WriteLine(JsonConvert.SerializeObject(d, Formatting.None));
            }
        }
    }
}
