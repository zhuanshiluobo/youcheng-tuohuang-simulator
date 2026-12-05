using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Observation;
using YC.AI.Policies;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace NoMadCity.AiSim
{
    /// <summary>
    /// 离线反事实微扰动标定器（严格仅位于离线 AiSim CLI，绝不进入运行时 YC.AI）：
    /// 在完整对局的不同回合/行动轮截取权威状态快照，使用共同随机数（CRN）运行未扰动基线续局与微扰动续局，
    /// 直接测定各类资源、行动、企业升级以及"移除己方影响力 / 弃手牌 / 拥挤度边际衰减"对终局分数的真实因果增量。
    /// </summary>
    internal static class ValueProbeRunner
    {
        private const double ScoreGoldAnchor = 12.0;

        private sealed class ProbeSpec
        {
            public string ProbeId;
            public string Group;
            public double UnitScale;
            public string Description;
            public Func<ProbeApplyContext, string, bool> Apply;
        }

        private sealed class ProbeApplyContext
        {
            public GameState State;
            public HeadlessMatchSession BranchHeadless;
            public BotObservation Observation;
            public int SeatId;
            public int Round;
            public int ActionRound;
            public int Seed;
            public SpatialValuationService Spatial;
            public BotCandidateAdapter CandidateAdapter;
            public ValueProfileService ValueProfile;
            public string SkipReason;
        }

        private sealed class SnapshotPoint
        {
            public int Seed;
            public int Round;
            public int ActionRound;
            public int SeatId;
            public GameState StateSnapshot;
            public int TotalBoardInfluences;
            public int OwnBoardInfluences;
            public int OwnSupplyRemaining;
            public int OwnHandCount;
            public int CumulativeDeployCount;
            public int CumulativeDispatchCount;
        }

        public sealed class ProbeSampleRecord
        {
            public string ProbeId;
            public string Group;
            public double UnitScale;
            public int Seed;
            public int Round;
            public int ActionRound;
            public int SeatId;
            public int BaselineScore;
            public int PerturbedScore;
            public double RawDeltaVP;
            public double UnitDeltaVP;
            public double UnitGoldEquiv;
            public int TotalBoardInfluences;
            public int OwnBoardInfluences;
            public int OwnSupplyRemaining;
            public int OwnHandCount;
            public int CumulativeDeployCount;
            public int CumulativeDispatchCount;
        }

        private sealed class WorkerProbePayload
        {
            public int TotalSnapshots;
            public int FailedBranches;
            public int SkippedProbes;
            public Dictionary<string, int> SkipReasons = new Dictionary<string, int>(StringComparer.Ordinal);
            public Dictionary<string, int> FailedReasons = new Dictionary<string, int>(StringComparer.Ordinal);
            public List<ProbeSampleRecord> Samples = new List<ProbeSampleRecord>();
        }

        private static readonly List<ProbeSpec> AllProbeSpecs = BuildProbeSpecs();

        private static List<ProbeSpec> BuildProbeSpecs()
        {
            return new List<ProbeSpec>
            {
                // 1. 等账面规模基础资源净增探针（统一对齐到账面 12~15，消除小额门槛偏差与方差放大）
                new ProbeSpec
                {
                    ProbeId = "res.originium",
                    Group = "resource",
                    UnitScale = 4.0,
                    Description = "+4 源岩（账面 12，按每 1 单位归一化）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Resources.Originium += 4; return true; }
                },
                new ProbeSpec
                {
                    ProbeId = "res.shard",
                    Group = "resource",
                    UnitScale = 4.0,
                    Description = "+4 源石碎片（账面 12，按每 1 单位归一化）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Resources.OriginiumShard += 4; return true; }
                },
                new ProbeSpec
                {
                    ProbeId = "res.iron",
                    Group = "resource",
                    UnitScale = 3.0,
                    Description = "+3 异铁（账面 12，按每 1 单位归一化）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Resources.Iron += 3; return true; }
                },
                new ProbeSpec
                {
                    ProbeId = "res.gold",
                    Group = "resource",
                    UnitScale = 12.0,
                    Description = "+12 金券（账面 12，按每 1 单位归一化）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Resources.GoldVoucher += 12; return true; }
                },
                new ProbeSpec
                {
                    ProbeId = "res.pure",
                    Group = "resource",
                    UnitScale = 1.0,
                    Description = "+1 至纯源石（账面 15，终局保底 1.0 VP）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Resources.PureOriginium += 1; return true; }
                },
                new ProbeSpec
                {
                    ProbeId = "res.score",
                    Group = "resource",
                    UnitScale = 1.0,
                    Description = "+1 分数（锚点自检，理论恒定 ~1.0 VP）",
                    Apply = (ctx, _) => { ctx.State.FindPlayer(ctx.SeatId).Score += 1; return true; }
                },

                // 1b. 直接等账面转化探针（账面 B = 0，直接测每 1 账面单位转换的真实 ΔVP，即 w[产出] - w[投入]）
                new ProbeSpec
                {
                    ProbeId = "swap.ori_to_gold",
                    Group = "swap",
                    UnitScale = 6.0,
                    Description = "-2 源岩 +6 金券（账面 6，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.Originium < 2) { ctx.SkipReason = "insufficient_ori"; return false; }
                        r.Originium -= 2; r.GoldVoucher += 6; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.gold_to_ori",
                    Group = "swap",
                    UnitScale = 6.0,
                    Description = "-6 金券 +2 源岩（账面 6，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.GoldVoucher < 6) { ctx.SkipReason = "insufficient_gold"; return false; }
                        r.GoldVoucher -= 6; r.Originium += 2; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.shard_to_gold",
                    Group = "swap",
                    UnitScale = 6.0,
                    Description = "-2 源石碎片 +6 金券（账面 6，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.OriginiumShard < 2) { ctx.SkipReason = "insufficient_shard"; return false; }
                        r.OriginiumShard -= 2; r.GoldVoucher += 6; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.gold_to_shard",
                    Group = "swap",
                    UnitScale = 6.0,
                    Description = "-6 金券 +2 源石碎片（账面 6，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.GoldVoucher < 6) { ctx.SkipReason = "insufficient_gold"; return false; }
                        r.GoldVoucher -= 6; r.OriginiumShard += 2; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.iron_to_gold",
                    Group = "swap",
                    UnitScale = 8.0,
                    Description = "-2 异铁 +8 金券（账面 8，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.Iron < 2) { ctx.SkipReason = "insufficient_iron"; return false; }
                        r.Iron -= 2; r.GoldVoucher += 8; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.gold_to_iron",
                    Group = "swap",
                    UnitScale = 8.0,
                    Description = "-8 金券 +2 异铁（账面 8，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.GoldVoucher < 8) { ctx.SkipReason = "insufficient_gold"; return false; }
                        r.GoldVoucher -= 8; r.Iron += 2; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.pure_to_gold",
                    Group = "swap",
                    UnitScale = 15.0,
                    Description = "-1 至纯源石 +15 金券（账面 15，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.PureOriginium < 1) { ctx.SkipReason = "insufficient_pure"; return false; }
                        r.PureOriginium -= 1; r.GoldVoucher += 15; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.gold_to_pure",
                    Group = "swap",
                    UnitScale = 15.0,
                    Description = "-15 金券 +1 至纯源石（账面 15，归一化为每 1 账面单位转化 ΔVP）",
                    Apply = (ctx, _) =>
                    {
                        var r = ctx.State.FindPlayer(ctx.SeatId).Resources;
                        if (r.GoldVoucher < 15) { ctx.SkipReason = "insufficient_gold"; return false; }
                        r.GoldVoucher -= 15; r.PureOriginium += 1; return true;
                    }
                },
                new ProbeSpec
                {
                    ProbeId = "swap.score_to_gold",
                    Group = "swap",
                    UnitScale = 1.0,
                    Description = "-1 分数 +15 金券（整笔 ΔVP，直接检验 15 金券相对 1 分的净盈亏）",
                    Apply = (ctx, _) =>
                    {
                        var pl = ctx.State.FindPlayer(ctx.SeatId);
                        if (pl.Score < 1) { ctx.SkipReason = "insufficient_score"; return false; }
                        pl.Score -= 1; pl.Resources.GoldVoucher += 15; return true;
                    }
                },

                // 2. 核心通用效果
                new ProbeSpec
                {
                    ProbeId = "effect.extra_main_action",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "+1 无限制主要行动额度",
                    Apply = ApplyExtraMainAction
                },
                new ProbeSpec
                {
                    ProbeId = "effect.place_influence",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "免费放置 1 枚己方影响力（选当前最优合法槽位）",
                    Apply = ApplyPlaceInfluence
                },
                new ProbeSpec
                {
                    ProbeId = "effect.dispatch_influence",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "免费移动 1 枚己方影响力（选当前最优合法迁移）",
                    Apply = ApplyDispatchInfluence
                },
                new ProbeSpec
                {
                    ProbeId = "effect.remove_opp_influence",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "免费移除 1 枚威胁最高的对手影响力",
                    Apply = ApplyRemoveOpponentInfluence
                },
                new ProbeSpec
                {
                    ProbeId = "effect.replace_influence",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "免费将 1 枚高价值对手影响力替换为己方影响力",
                    Apply = ApplyReplaceInfluence
                },
                new ProbeSpec
                {
                    ProbeId = "effect.enterprise_upgrade",
                    Group = "effect",
                    UnitScale = 1.0,
                    Description = "免费提升 1 级最优合作企业（走真实 Effect 节点含到达奖励）",
                    Apply = ApplyEnterpriseUpgrade
                },

                // 3. DIY 平衡三大核心专测：移除己方影响力与弃手牌
                new ProbeSpec
                {
                    ProbeId = "cost.remove_own_influence_min",
                    Group = "diy_cost",
                    UnitScale = 1.0,
                    Description = "移除己方 1 枚最不重要的场上影响力（贴近真实玩家择优止损代价）",
                    Apply = (ctx, _) => ApplyRemoveOwnInfluence(ctx, randomPick: false)
                },
                new ProbeSpec
                {
                    ProbeId = "cost.remove_own_influence_rand",
                    Group = "diy_cost",
                    UnitScale = 1.0,
                    Description = "随机移除己方 1 枚场上影响力（均值参考代价）",
                    Apply = (ctx, _) => ApplyRemoveOwnInfluence(ctx, randomPick: true)
                },
                new ProbeSpec
                {
                    ProbeId = "cost.discard_hand_card_min",
                    Group = "diy_cost",
                    UnitScale = 1.0,
                    Description = "将手牌中估值最低的 1 张角色牌置入弃牌区（真实玩家弃牌代价）",
                    Apply = (ctx, _) => ApplyDiscardHandCard(ctx, randomPick: false)
                },
                new ProbeSpec
                {
                    ProbeId = "cost.discard_hand_card_rand",
                    Group = "diy_cost",
                    UnitScale = 1.0,
                    Description = "随机将 1 张手牌角色牌置入弃牌区（均值参考代价）",
                    Apply = (ctx, _) => ApplyDiscardHandCard(ctx, randomPick: true)
                }
            };
        }

        public static int Run(Dictionary<string, string> opts)
        {
            int parallel = Math.Max(1, Program.GetInt(opts, "parallel", 4));
            int players = Program.GetInt(opts, "players", 4);
            var modeCfg = Program.ResolveModeConfig(opts, "enterprise");
            string policyId = Program.GetStr(opts, "policy", "hard_mix");
            string policyConfig = Program.GetStr(opts, "policy-config", null);
            int maxCmds = Program.GetInt(opts, "max-commands", 3000);
            bool inProcess = Program.GetBool(opts, "in-process");
            bool includeSamples = Program.GetBool(opts, "include-samples");
            bool workerRawMode = Program.GetBool(opts, "worker-raw");
            bool verbose = Program.GetBool(opts, "verbose");
            string outPath = Program.GetStr(opts, "out", null);
            string contentRoot = Program.ResolveContentRoot(opts);

            List<int> seeds;
            int randomSeedCount = Program.GetInt(opts, "random-seeds", 0);
            if (randomSeedCount > 0)
            {
                seeds = GenerateDistinctRandomSeeds(randomSeedCount);
            }
            else
            {
                seeds = ParseIntList(Program.GetStr(opts, "seeds", "1001,1002,1003,1004"));
            }
            var rounds = new HashSet<int>(ParseIntList(Program.GetStr(opts, "rounds", "1,2,3,4,5,6,7,8")));
            var actionRounds = new HashSet<int>(ParseIntList(Program.GetStr(opts, "action-rounds", "1,2")));
            var seats = new HashSet<int>(ParseIntList(Program.GetStr(opts, "seats", "1")).Where(s => s >= 1 && s <= players));
            if (seats.Count == 0) seats.Add(1);

            string probesRaw = Program.GetStr(opts, "probes", "all");
            List<ProbeSpec> activeProbes;
            if (string.Equals(probesRaw, "all", StringComparison.OrdinalIgnoreCase))
            {
                activeProbes = AllProbeSpecs;
            }
            else
            {
                var requested = new HashSet<string>(
                    probesRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
                    StringComparer.OrdinalIgnoreCase);
                activeProbes = AllProbeSpecs.Where(p => requested.Contains(p.ProbeId)).ToList();
                if (activeProbes.Count == 0)
                {
                    Console.Error.WriteLine("No valid probes matched --probes=" + probesRaw);
                    Console.Error.WriteLine("Available probes: " + string.Join(", ", AllProbeSpecs.Select(p => p.ProbeId)));
                    return 1;
                }
            }

            var totalSw = Stopwatch.StartNew();
            WorkerProbePayload combined;

            if (parallel > 1 && seeds.Count > 1 && !inProcess)
            {
                int workerCount = Math.Min(parallel, seeds.Count);
                var buckets = Enumerable.Range(0, workerCount).Select(_ => new List<int>()).ToArray();
                for (int i = 0; i < seeds.Count; i++) buckets[i % workerCount].Add(seeds[i]);

                var commonArgs = new List<string>
                {
                    "--players", players.ToString(CultureInfo.InvariantCulture),
                    "--mode", modeCfg.ModeLabel,
                    "--expansions", string.Join(",", modeCfg.Expansions),
                    "--policy", policyId,
                    "--rounds", string.Join(",", rounds.OrderBy(x => x)),
                    "--action-rounds", string.Join(",", actionRounds.OrderBy(x => x)),
                    "--seats", string.Join(",", seats.OrderBy(x => x)),
                    "--probes", string.Join(",", activeProbes.Select(p => p.ProbeId)),
                    "--max-commands", maxCmds.ToString(CultureInfo.InvariantCulture),
                    "--content", contentRoot,
                    "--worker-raw"
                };
                if (!string.IsNullOrWhiteSpace(policyConfig))
                {
                    commonArgs.Add("--policy-config");
                    commonArgs.Add(Path.GetFullPath(policyConfig));
                }
                if (verbose) commonArgs.Add("--verbose");

                var workerPayloads = Program.RunMultiProcessWorkers(
                    "probe-values",
                    commonArgs,
                    workerCount,
                    (w, _) => new List<string> { "--seeds", string.Join(",", buckets[w]) },
                    path => new List<WorkerProbePayload> { JsonConvert.DeserializeObject<WorkerProbePayload>(File.ReadAllText(path)) });

                combined = MergePayloads(workerPayloads);
            }
            else
            {
                combined = RunSeedsInProcess(
                    seeds, players, modeCfg, policyId, policyConfig, maxCmds, contentRoot,
                    rounds, actionRounds, seats, activeProbes, parallel, verbose, outPath);
            }

            totalSw.Stop();

            if (workerRawMode)
            {
                string rawJson = JsonConvert.SerializeObject(combined, Formatting.None);
                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    string fullOut = Path.GetFullPath(outPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                    File.WriteAllText(fullOut, rawJson);
                }
                else
                {
                    Console.WriteLine(rawJson);
                }
                return 0;
            }

            var report = BuildReport(
                modeCfg, policyId, policyConfig, players, seeds, rounds, actionRounds, seats,
                activeProbes, combined, totalSw.Elapsed.TotalSeconds, includeSamples);

            string json = JsonConvert.SerializeObject(report, Formatting.Indented);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullOut = Path.GetFullPath(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                File.WriteAllText(fullOut, json);
            }
            Console.WriteLine(json);
            return combined.Samples.Count > 0 ? 0 : 2;
        }

        private static WorkerProbePayload RunSeedsInProcess(
            List<int> seeds,
            int players,
            Program.ResolvedModeConfig modeCfg,
            string policyId,
            string policyConfig,
            int maxCmds,
            string contentRoot,
            HashSet<int> rounds,
            HashSet<int> actionRounds,
            HashSet<int> seats,
            List<ProbeSpec> activeProbes,
            int parallel,
            bool verbose,
            string progressAnchorPath)
        {
            var threadPack = new ThreadLocal<ExternalContentPack>(() => ExternalContentPack.Load(contentRoot));
            var payloads = new ConcurrentBag<WorkerProbePayload>();
            int seedParallel = Math.Max(1, Math.Min(parallel, seeds.Count));
            int branchParallel = Math.Max(1, parallel / seedParallel);

            Parallel.ForEach(seeds, new ParallelOptions { MaxDegreeOfParallelism = seedParallel }, seed =>
            {
                var p = RunSingleSeed(
                    seed, players, modeCfg, policyId, policyConfig, maxCmds, contentRoot,
                    threadPack.Value, rounds, actionRounds, seats, activeProbes, branchParallel, verbose, progressAnchorPath);
                payloads.Add(p);
            });

            return MergePayloads(payloads);
        }

        private static void AppendProgressLine(string progressFile, string line)
        {
            if (string.IsNullOrWhiteSpace(progressFile)) return;
            try
            {
                string dir = Path.GetDirectoryName(progressFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(progressFile, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
            }
            catch { }
        }

        private static WorkerProbePayload RunSingleSeed(
            int seed,
            int players,
            Program.ResolvedModeConfig modeCfg,
            string policyId,
            string policyConfig,
            int maxCmds,
            string contentRoot,
            ExternalContentPack pack,
            HashSet<int> targetRounds,
            HashSet<int> targetActionRounds,
            HashSet<int> targetSeats,
            List<ProbeSpec> activeProbes,
            int branchParallel,
            bool verbose,
            string progressAnchorPath)
        {
            var payload = new WorkerProbePayload();
            string gameId = $"probe-{modeCfg.ModeLabel}-{players}-{seed}";
            string progressFile = !string.IsNullOrWhiteSpace(progressAnchorPath) ? progressAnchorPath + ".progress" : null;
            var seedSw = Stopwatch.StartNew();

            HeadlessMatchSession CreateSession(ExternalContentPack localPack) => HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = localPack,
                PlayerCount = players,
                RuleModeId = modeCfg.RuleModeId,
                EnabledExpansionIds = new List<string>(modeCfg.Expansions),
                ExplicitSeed = seed,
                GameId = gameId,
                FastMode = true,
                FullValidationMode = false
            });

            var baseHeadless = CreateSession(pack);
            var seatPolicies = BuildSeatPolicies(players, seed, policyId, policyConfig, baseHeadless.MapQuery);

            int cumulativeDeploy = 0;
            int cumulativeDispatch = 0;
            baseHeadless.Session.CommandCommitted += (cmd, _, __) =>
            {
                if (cmd.Kind == GameCommandKind.DeployInfluence) cumulativeDeploy++;
                else if (cmd.Kind == GameCommandKind.DispatchInfluence) cumulativeDispatch++;
            };

            var snapshots = new List<SnapshotPoint>();
            var capturedKeys = new HashSet<string>(StringComparer.Ordinal);

            var baseCoordinator = CreateCoordinator(baseHeadless, seatPolicies, seed * 31, gameId);
            var baseReport = baseCoordinator.RunHeadlessEpisode(
                baseHeadless.Session,
                seed,
                maxCommands: maxCmds,
                recordDecisions: false,
                beforeDecision: (_, obs) =>
                {
                    if (obs == null || obs.OpenRequests.Count > 0) return;
                    if (obs.Phase != GamePhase.ActionRound1 && obs.Phase != GamePhase.ActionRound2) return;
                    int ar = obs.Phase == GamePhase.ActionRound1 ? 1 : 2;
                    if (!targetRounds.Contains(obs.Round) || !targetActionRounds.Contains(ar) || !targetSeats.Contains(obs.SeatPlayerId)) return;
                    if (obs.Self == null || obs.Self.CompletedMainActionsThisTurn > 0 || obs.Self.ActedMainActionThisTurn) return;

                    string key = $"{obs.Round}:{ar}:{obs.SeatPlayerId}";
                    if (!capturedKeys.Add(key)) return;

                    var st = baseHeadless.Session.State;
                    var pl = st.FindPlayer(obs.SeatPlayerId);
                    int rulePlaced = st.EffectRuntime?.RuleEvents?.Count(e => e.EventType == InfluenceEventTypeIds.InfluencePlaced) ?? 0;
                    int ruleMoved = st.EffectRuntime?.RuleEvents?.Count(e => e.EventType == InfluenceEventTypeIds.InfluenceMoved) ?? 0;
                    snapshots.Add(new SnapshotPoint
                    {
                        Seed = seed,
                        Round = obs.Round,
                        ActionRound = ar,
                        SeatId = obs.SeatPlayerId,
                        StateSnapshot = GameStateCloneService.DeepClone(st),
                        TotalBoardInfluences = st.Map.Influences.Count,
                        OwnBoardInfluences = st.Map.Influences.Count(i => i.PlayerId == obs.SeatPlayerId),
                        OwnSupplyRemaining = pl?.InfluenceSupply ?? 0,
                        OwnHandCount = pl?.HandCardIds?.Count ?? 0,
                        CumulativeDeployCount = Math.Max(cumulativeDeploy, rulePlaced),
                        CumulativeDispatchCount = Math.Max(cumulativeDispatch, ruleMoved)
                    });
                });

            payload.TotalSnapshots += snapshots.Count;
            string baseLine = $"seed={seed} base ok={baseReport.Succeeded} snapshots={snapshots.Count} t={seedSw.Elapsed.TotalSeconds:F1}s";
            AppendProgressLine(progressFile, baseLine);
            if (verbose)
            {
                Console.Error.WriteLine("[probe] " + baseLine);
            }
            if (!baseReport.Succeeded || snapshots.Count == 0)
            {
                if (!baseReport.Succeeded)
                {
                    payload.FailedBranches++;
                    IncrementDict(payload.FailedReasons, "base:" + (baseReport.FailureReason ?? "unknown"));
                }
                return payload;
            }

            // 每工作线程复用独立可重载 HeadlessMatchSession，支持单种子内跨探针并发执行
            var workerState = new ThreadLocal<(HeadlessMatchSession Headless, List<IBotPolicy> Policies, SpatialValuationService Spatial, BotCandidateAdapter Adapter)>(() =>
            {
                var localPack = branchParallel > 1 ? ExternalContentPack.Load(contentRoot) : pack;
                var h = CreateSession(localPack);
                var pols = BuildSeatPolicies(players, seed, policyId, policyConfig, h.MapQuery);
                var sp = new SpatialValuationService(h.MapQuery);
                var ad = new BotCandidateAdapter(h.MapQuery, h.ActiveCatalog.ContentDefinitions, h.ActiveCatalog.TextCatalog, h.EffectRegistry);
                return (h, pols, sp, ad);
            });

            var syncLock = new object();

            foreach (var snap in snapshots)
            {
                int crnBaseSeed = ComputeCrnSeed(snap.Seed, snap.Round, snap.ActionRound, snap.SeatId);
                var mainWorker = workerState.Value;

                // A. 共同随机数（CRN）基线续局
                var baseWork = GameStateCloneService.DeepClone(snap.StateSnapshot);
                if (!TryRunBranchToEnd(mainWorker.Headless, baseWork, mainWorker.Policies, crnBaseSeed, gameId, maxCmds, snap.SeatId, out int baselineScore, out string baseFail))
                {
                    lock (syncLock)
                    {
                        payload.FailedBranches++;
                        IncrementDict(payload.FailedReasons, "baseline:" + baseFail);
                    }
                    continue;
                }

                // 预构建一份快照只读视图用于确定性选点（供 place/dispatch/remove/discard 探针）
                mainWorker.Headless.Session.ReplaceState(GameStateCloneService.DeepClone(snap.StateSnapshot));
                var snapView = mainWorker.Headless.Session.ProjectFor(GameStateViewer.Player(snap.SeatId));
                var snapObs = BotObservationBuilder.Build(snapView, snap.SeatId);

                string snapLine = $"seed={seed} R{snap.Round} AR{snap.ActionRound} P{snap.SeatId} baseline={baselineScore} t={seedSw.Elapsed.TotalSeconds:F1}s (running {activeProbes.Count} probes, parallel={branchParallel})";
                AppendProgressLine(progressFile, snapLine);
                if (verbose)
                {
                    Console.Error.WriteLine("[probe] " + snapLine);
                }

                // B. 逐个施加微扰动并以相同 CRN 续局至终局（单种子时并发跑各探针分支）
                Parallel.ForEach(activeProbes, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, branchParallel) }, probe =>
                {
                    var w = workerState.Value;
                    var seatPolicy = w.Policies[snap.SeatId - 1];
                    var seatVp = (seatPolicy as TacticalDecisionService)?.ValueProfile ?? new ValueProfileService();
                    var workState = GameStateCloneService.DeepClone(snap.StateSnapshot);
                    var ctx = new ProbeApplyContext
                    {
                        State = workState,
                        BranchHeadless = w.Headless,
                        Observation = snapObs,
                        SeatId = snap.SeatId,
                        Round = snap.Round,
                        ActionRound = snap.ActionRound,
                        Seed = snap.Seed,
                        Spatial = w.Spatial,
                        CandidateAdapter = w.Adapter,
                        ValueProfile = seatVp
                    };

                    bool applied = false;
                    try
                    {
                        applied = probe.Apply(ctx, probe.ProbeId);
                    }
                    catch (Exception ex)
                    {
                        ctx.SkipReason = "exception:" + ex.GetType().Name + ":" + ex.Message;
                        applied = false;
                    }

                    if (!applied)
                    {
                        lock (syncLock)
                        {
                            payload.SkippedProbes++;
                            IncrementDict(payload.SkipReasons, $"{probe.ProbeId}:{ctx.SkipReason ?? "precondition"}");
                        }
                        return;
                    }

                    if (!TryRunBranchToEnd(w.Headless, workState, w.Policies, crnBaseSeed, gameId, maxCmds, snap.SeatId, out int perturbedScore, out string branchFail))
                    {
                        lock (syncLock)
                        {
                            payload.FailedBranches++;
                            IncrementDict(payload.FailedReasons, $"{probe.ProbeId}:{branchFail}");
                        }
                        return;
                    }

                    double rawDelta = perturbedScore - baselineScore;
                    double unitDelta = rawDelta / Math.Max(1e-9, probe.UnitScale);
                    var sample = new ProbeSampleRecord
                    {
                        ProbeId = probe.ProbeId,
                        Group = probe.Group,
                        UnitScale = probe.UnitScale,
                        Seed = snap.Seed,
                        Round = snap.Round,
                        ActionRound = snap.ActionRound,
                        SeatId = snap.SeatId,
                        BaselineScore = baselineScore,
                        PerturbedScore = perturbedScore,
                        RawDeltaVP = rawDelta,
                        UnitDeltaVP = Math.Round(unitDelta, 4),
                        UnitGoldEquiv = Math.Round(unitDelta * ScoreGoldAnchor, 3),
                        TotalBoardInfluences = snap.TotalBoardInfluences,
                        OwnBoardInfluences = snap.OwnBoardInfluences,
                        OwnSupplyRemaining = snap.OwnSupplyRemaining,
                        OwnHandCount = snap.OwnHandCount,
                        CumulativeDeployCount = snap.CumulativeDeployCount,
                        CumulativeDispatchCount = snap.CumulativeDispatchCount
                    };
                    lock (syncLock)
                    {
                        payload.Samples.Add(sample);
                    }
                });
            }

            AppendProgressLine(progressFile, $"seed={seed} DONE samples={payload.Samples.Count} failed={payload.FailedBranches} skipped={payload.SkippedProbes} t={seedSw.Elapsed.TotalSeconds:F1}s");
            return payload;
        }

        private static void IncrementDict(Dictionary<string, int> dict, string key)
        {
            if (string.IsNullOrEmpty(key)) key = "unknown";
            dict.TryGetValue(key, out int prev);
            dict[key] = prev + 1;
        }

        private static bool TryRunBranchToEnd(
            HeadlessMatchSession branchHeadless,
            GameState workState,
            List<IBotPolicy> seatPolicies,
            int crnBaseSeed,
            string gameId,
            int maxCmds,
            int targetSeatId,
            out int finalScore,
            out string failDiag)
        {
            finalScore = 0;
            failDiag = string.Empty;
            try
            {
                branchHeadless.Session.ReplaceState(workState);
                var coord = CreateCoordinator(branchHeadless, seatPolicies, crnBaseSeed, gameId);
                var rep = coord.RunHeadlessEpisode(branchHeadless.Session, crnBaseSeed, maxCommands: maxCmds);
                if (!rep.Succeeded)
                {
                    failDiag = string.IsNullOrEmpty(rep.FailureReason) ? "run_not_succeeded" : rep.FailureReason;
                    return false;
                }

                var st = branchHeadless.Session.State;
                var fs = st.FinalScoring?.PlayerScores?.FirstOrDefault(x => x.PlayerId == targetSeatId);
                finalScore = fs != null ? fs.TotalScore : (st.FindPlayer(targetSeatId)?.Score ?? 0);
                return true;
            }
            catch (Exception ex)
            {
                failDiag = ex.GetType().Name + ":" + ex.Message;
                return false;
            }
        }

        private static List<IBotPolicy> BuildSeatPolicies(int players, int seed, string policyId, string policyConfig, IMapQueryService mapQuery)
        {
            bool cleanAuto = string.IsNullOrWhiteSpace(policyConfig) &&
                             string.Equals(policyId, "hard_clean_auto", StringComparison.OrdinalIgnoreCase);
            bool useMixedRoutes = string.IsNullOrWhiteSpace(policyConfig) &&
                                  (string.Equals(policyId, "hard_mix", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(policyId, "hard_clean_mix", StringComparison.OrdinalIgnoreCase));
            bool cleanPrior = string.Equals(policyId, "hard_clean_mix", StringComparison.OrdinalIgnoreCase);
            var assignedRoutes = useMixedRoutes ? BotDifficultyCatalog.AssignRoutesForBots(players, seed) : null;
            IBotPolicy shared = null;
            if (cleanAuto)
            {
                // 干净单调先验 + 第三层自主动态路线（hard_clean_auto）：
                // 保留完整第三层自主路线/企业聚焦/连招能力，同时将第一层基础表重置为 CreateDefault()（K=12 干净单调先验）避免旧曲线自激
                var bundle = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto);
                var cleanBase = ValueProfileFactory.CreateDefault("yc.value_profile.clean_prior.auto.v2");
                bundle.ValueProfile.RoundConversionCurves = cleanBase.RoundConversionCurves;
                bundle.ValueProfile.EffectReferenceValues = cleanBase.EffectReferenceValues;
                bundle.ValueProfile.ReferencePrices = cleanBase.ReferencePrices;
                bundle.ValueProfile.ProfileVersion = "yc.value_profile.clean_prior.auto.v2";
                shared = new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, "hard_clean_auto");
            }
            else if (!useMixedRoutes)
            {
                shared = Program.CreatePolicy(policyId, mapQuery, policyConfig);
            }

            var list = new List<IBotPolicy>(players);
            for (int p = 1; p <= players; p++)
            {
                if (!useMixedRoutes)
                {
                    list.Add(shared);
                }
                else if (!cleanPrior)
                {
                    list.Add(BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, assignedRoutes[p - 1], mapQuery));
                }
                else
                {
                    // 干净单调先验混合策略：保留红区/蹲坑路线空间骨架，但将基础效果与资源转化曲线重置回 CreateDefault() 干净单调先验，
                    // 彻底剥离旧版失真探针曲线，避免采样被歪策略自激污染。
                    var bundle = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced, assignedRoutes[p - 1]);
                    var cleanBase = ValueProfileFactory.CreateDefault("yc.value_profile.clean_prior.v1");
                    bundle.ValueProfile.RoundConversionCurves = cleanBase.RoundConversionCurves;
                    bundle.ValueProfile.EffectReferenceValues = cleanBase.EffectReferenceValues;
                    bundle.ValueProfile.ReferencePrices = cleanBase.ReferencePrices;
                    bundle.ValueProfile.ProfileVersion = "yc.value_profile.clean_prior." + bundle.RouteStrategyId;
                    list.Add(new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, "hard_clean_" + bundle.RouteStrategyId));
                }
            }
            return list;
        }

        private static BotSeatCoordinator CreateCoordinator(
            HeadlessMatchSession headless,
            List<IBotPolicy> seatPolicies,
            int baseSeed,
            string gameId)
        {
            var coord = new BotSeatCoordinator(
                headless.MapQuery,
                headless.ActiveCatalog.ContentDefinitions,
                headless.ActiveCatalog.TextCatalog,
                headless.EffectRegistry);
            for (int p = 1; p <= seatPolicies.Count; p++)
            {
                coord.RegisterBotSeat(p, seatPolicies[p - 1], baseSeed + p, gameId);
            }
            return coord;
        }

        private static int ComputeCrnSeed(int seed, int round, int actionRound, int seatId)
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + seed;
                h = h * 31 + round;
                h = h * 31 + actionRound;
                h = h * 31 + seatId;
                return (h & 0x7fffffff) % 10000000 + 1000;
            }
        }

        // =========================================================================
        // 各类规则合法微扰动算子（全部通过 ItemZoneQuery.TryValidate 校验）
        // =========================================================================

        private static bool ApplyExtraMainAction(ProbeApplyContext ctx, string _)
        {
            var svc = new MainActionBudgetService();
            svc.GrantAdditionalMainActions(ctx.State, ctx.SeatId, 1, Array.Empty<string>());
            return true;
        }

        private static bool ApplyPlaceInfluence(ProbeApplyContext ctx, string _)
        {
            var supplyZone = FindPlayerZone(ctx.State, "core.zone.player_supply", ctx.SeatId);
            var marker = FindPlayerSupplyMarker(ctx.State, supplyZone, ctx.SeatId);
            if (marker == null) { ctx.SkipReason = "empty_supply"; return false; }

            var legalSlots = ctx.BranchHeadless.InfluenceService.GetLegalPlacementSlotIds(ctx.State, ctx.SeatId, requireSupply: true);
            if (legalSlots == null || legalSlots.Count == 0) { ctx.SkipReason = "no_legal_slot"; return false; }

            string bestSlot = null;
            double bestVal = double.NegativeInfinity;
            foreach (string slot in legalSlots)
            {
                double v = ctx.Spatial.EvaluateCandidateSpatialDelta(
                    ctx.Observation,
                    new BotCandidate { Category = "deploy_influence", TargetId = slot },
                    ctx.ValueProfile);
                if (v > bestVal) { bestVal = v; bestSlot = slot; }
            }
            if (string.IsNullOrEmpty(bestSlot)) { ctx.SkipReason = "no_best_slot"; return false; }

            var destZone = ctx.State.ItemZones.Zones.Find(z => z.TemplateId == "core.zone.influence_slots" && z.LegalSlotIds.Contains(bestSlot));
            return MoveItemDirect(ctx.State, marker, destZone, bestSlot, out ctx.SkipReason);
        }

        private static bool ApplyDispatchInfluence(ProbeApplyContext ctx, string _)
        {
            var ownItems = GetBoardInfluenceItems(ctx.State, i => i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId == ctx.SeatId);
            if (ownItems.Count == 0) { ctx.SkipReason = "no_own_influence"; return false; }

            ItemInstanceState bestItem = null;
            string bestTargetSlot = null;
            double bestVal = double.NegativeInfinity;

            foreach (var item in ownItems)
            {
                var targets = ctx.BranchHeadless.InfluenceService.GetLegalMovementSlotIds(ctx.State, item.ItemId);
                if (targets == null || targets.Count == 0) continue;
                foreach (string slot in targets)
                {
                    if (string.Equals(slot, item.SlotId, StringComparison.Ordinal)) continue;
                    double v = ctx.Spatial.EvaluateCandidateSpatialDelta(
                        ctx.Observation,
                        new BotCandidate { Category = "dispatch_influence", SourceId = item.ItemId, TargetId = slot },
                        ctx.ValueProfile);
                    if (v > bestVal)
                    {
                        bestVal = v;
                        bestItem = item;
                        bestTargetSlot = slot;
                    }
                }
            }

            if (bestItem == null || string.IsNullOrEmpty(bestTargetSlot))
            {
                ctx.SkipReason = "no_legal_move";
                return false;
            }

            var destZone = ctx.State.ItemZones.Zones.Find(z => z.TemplateId == "core.zone.influence_slots" && z.LegalSlotIds.Contains(bestTargetSlot));
            return MoveItemDirect(ctx.State, bestItem, destZone, bestTargetSlot, out ctx.SkipReason);
        }

        private static bool ApplyRemoveOpponentInfluence(ProbeApplyContext ctx, string _)
        {
            var oppItems = GetBoardInfluenceItems(ctx.State,
                i => i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId > 0 && i.OwnerSubject.PlayerId != ctx.SeatId);
            if (oppItems.Count == 0) { ctx.SkipReason = "no_opp_influence"; return false; }

            ItemInstanceState bestItem = null;
            double bestVal = double.NegativeInfinity;
            foreach (var item in oppItems)
            {
                double v = ctx.Spatial.EvaluateCandidateSpatialDelta(
                    ctx.Observation,
                    new BotCandidate { Category = "interaction", RequestKind = "effect.influence.remove.target", TargetId = item.ItemId },
                    ctx.ValueProfile);
                if (v > bestVal) { bestVal = v; bestItem = item; }
            }
            if (bestItem == null) { ctx.SkipReason = "no_target"; return false; }

            var oppSupply = FindPlayerZone(ctx.State, "core.zone.player_supply", bestItem.OwnerSubject.PlayerId);
            return MoveItemDirect(ctx.State, bestItem, oppSupply, string.Empty, out ctx.SkipReason);
        }

        private static bool ApplyReplaceInfluence(ProbeApplyContext ctx, string _)
        {
            var ownSupply = FindPlayerZone(ctx.State, "core.zone.player_supply", ctx.SeatId);
            var ownMarker = FindPlayerSupplyMarker(ctx.State, ownSupply, ctx.SeatId);
            if (ownMarker == null) { ctx.SkipReason = "empty_supply"; return false; }

            var oppItems = GetBoardInfluenceItems(ctx.State,
                i => i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId > 0 && i.OwnerSubject.PlayerId != ctx.SeatId);
            if (oppItems.Count == 0) { ctx.SkipReason = "no_opp_influence"; return false; }

            ItemInstanceState bestItem = null;
            double bestVal = double.NegativeInfinity;
            foreach (var item in oppItems)
            {
                double v = ctx.Spatial.EvaluateCandidateSpatialDelta(
                    ctx.Observation,
                    new BotCandidate { Category = "interaction", RequestKind = "effect.influence.replace.target", TargetId = item.ItemId },
                    ctx.ValueProfile);
                if (v > bestVal) { bestVal = v; bestItem = item; }
            }
            if (bestItem == null) { ctx.SkipReason = "no_target"; return false; }

            var slotZone = ctx.State.ItemZones.Zones.Find(z => z.ZoneId == bestItem.ZoneId);
            string targetSlotId = bestItem.SlotId;
            var oppSupply = FindPlayerZone(ctx.State, "core.zone.player_supply", bestItem.OwnerSubject.PlayerId);
            if (slotZone == null || string.IsNullOrEmpty(targetSlotId) || oppSupply == null)
            {
                ctx.SkipReason = "missing_replace_zone";
                return false;
            }

            if (!MoveItemDirect(ctx.State, bestItem, oppSupply, string.Empty, out ctx.SkipReason))
            {
                return false;
            }
            return MoveItemDirect(ctx.State, ownMarker, slotZone, targetSlotId, out ctx.SkipReason);
        }

        private static bool ApplyRemoveOwnInfluence(ProbeApplyContext ctx, bool randomPick)
        {
            var ownItems = GetBoardInfluenceItems(ctx.State,
                i => i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId == ctx.SeatId);
            if (ownItems.Count == 0) { ctx.SkipReason = "no_own_influence"; return false; }

            ItemInstanceState chosen;
            if (randomPick)
            {
                int idx = Math.Abs(ComputeCrnSeed(ctx.Seed, ctx.Round, ctx.ActionRound, ctx.SeatId * 97 + 13)) % ownItems.Count;
                chosen = ownItems[idx];
            }
            else
            {
                // EvaluateInfluenceRemovalValue 对己方影响力返回负数，数值越大（越接近 0）代表移除损失越小
                chosen = ownItems[0];
                double leastLossScore = double.NegativeInfinity;
                foreach (var item in ownItems)
                {
                    double v = ctx.Spatial.EvaluateCandidateSpatialDelta(
                        ctx.Observation,
                        new BotCandidate { Category = "interaction", RequestKind = "effect.influence.remove.target", TargetId = item.ItemId },
                        ctx.ValueProfile);
                    if (v > leastLossScore) { leastLossScore = v; chosen = item; }
                }
            }

            var ownSupply = FindPlayerZone(ctx.State, "core.zone.player_supply", ctx.SeatId);
            return MoveItemDirect(ctx.State, chosen, ownSupply, string.Empty, out ctx.SkipReason);
        }

        private static bool ApplyDiscardHandCard(ProbeApplyContext ctx, bool randomPick)
        {
            var handZone = FindPlayerZone(ctx.State, "core.zone.character_hand", ctx.SeatId);
            var discardZone = FindPlayerZone(ctx.State, "core.zone.character_discard", ctx.SeatId);
            if (handZone == null || discardZone == null) { ctx.SkipReason = "missing_card_zone"; return false; }

            var handItems = ctx.State.ItemZones.Items
                .Where(i => i.ZoneId == handZone.ZoneId)
                .OrderBy(i => i.ItemId, StringComparer.Ordinal)
                .ToList();
            if (handItems.Count == 0) { ctx.SkipReason = "empty_hand"; return false; }

            ItemInstanceState chosen;
            if (randomPick)
            {
                int idx = Math.Abs(ComputeCrnSeed(ctx.Seed, ctx.Round, ctx.ActionRound, ctx.SeatId * 131 + 29)) % handItems.Count;
                chosen = handItems[idx];
            }
            else
            {
                chosen = handItems[0];
                double minVal = double.PositiveInfinity;
                foreach (var item in handItems)
                {
                    double v = ctx.CandidateAdapter.EstimateCharacterCardValue(ctx.Observation.View, ctx.SeatId, item.DefinitionId, ctx.ValueProfile);
                    if (v < minVal) { minVal = v; chosen = item; }
                }
            }

            return MoveItemDirect(ctx.State, chosen, discardZone, string.Empty, out ctx.SkipReason);
        }

        private static bool ApplyEnterpriseUpgrade(ProbeApplyContext ctx, string _)
        {
            var entDefs = ctx.BranchHeadless.EffectRegistry?.EnterpriseDefinitions;
            if (entDefs == null) { ctx.SkipReason = "enterprise_disabled"; return false; }

            var entQuery = new EnterpriseStateQuery(entDefs);
            var activeIds = entQuery.GetEnterpriseItemIds(ctx.State);
            if (activeIds == null || activeIds.Count == 0) { ctx.SkipReason = "no_active_enterprise"; return false; }

            string bestEntId = null;
            double bestPriority = double.NegativeInfinity;
            foreach (string entId in activeIds)
            {
                int level = entQuery.GetLevel(ctx.State, ctx.SeatId, entId);
                if (level < 0 || level >= 5) continue;
                // 优先选择下一级可触发到达奖励（1/3/5）的企业，其次等级更高的合作企业
                double prio = (level == 0 || level == 2 || level == 4 ? 10.0 : 0.0) + level * 1.5;
                if (prio > bestPriority)
                {
                    bestPriority = prio;
                    bestEntId = entId;
                }
            }
            if (string.IsNullOrEmpty(bestEntId)) { ctx.SkipReason = "all_enterprises_max_or_unlinked"; return false; }

            int levelBefore = entQuery.GetLevel(ctx.State, ctx.SeatId, bestEntId);
            var spec = EnterpriseEffectExecutor.UpgradeSpec(ctx.SeatId, bestEntId, 1);
            spec.SourceId = "probe.enterprise_upgrade";
            spec.StableKey = $"probe_ent_r{ctx.Round}_ar{ctx.ActionRound}_p{ctx.SeatId}";
            var executor = new EffectExecutor(ctx.State, ctx.BranchHeadless.EffectRegistry);
            string nodeId = executor.CreateRoot(spec, $"r{ctx.Round}", "probe.enterprise_upgrade");
            executor.RunUntilQuiescent();

            if (ctx.State.EffectRuntime.Status == EffectRuntimeStatus.PausedFault ||
                !string.IsNullOrEmpty(ctx.State.EffectRuntime.LastFaultCode))
            {
                ctx.SkipReason = "enterprise_upgrade_fault:" + ctx.State.EffectRuntime.LastFaultCode;
                return false;
            }

            var createdNode = ctx.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == nodeId);
            int levelAfter = entQuery.GetLevel(ctx.State, ctx.SeatId, bestEntId);
            if (createdNode == null ||
                createdNode.Status == EffectNodeStatus.Failed ||
                createdNode.Status == EffectNodeStatus.Faulted ||
                levelAfter <= levelBefore)
            {
                ctx.SkipReason = $"enterprise_upgrade_noop:status={createdNode?.Status}:reason={createdNode?.FailureReason}:lvl={levelBefore}->{levelAfter}";
                return false;
            }
            return true;
        }

        private static ZoneInstanceState FindPlayerZone(GameState state, string templateId, int playerId)
            => state.ItemZones.Zones.Find(z => z.TemplateId == templateId && z.OwnerPlayerId == playerId);

        private static ItemInstanceState FindPlayerSupplyMarker(GameState state, ZoneInstanceState supplyZone, int playerId)
        {
            if (supplyZone == null) return null;
            return state.ItemZones.Items
                .Where(i => i.ZoneId == supplyZone.ZoneId &&
                            i.TypeId == "core.player_marker" &&
                            i.OwnerSubject.Kind == ItemSubjectKind.Player &&
                            i.OwnerSubject.PlayerId == playerId)
                .OrderBy(i => i.ItemId, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        private static List<ItemInstanceState> GetBoardInfluenceItems(GameState state, Func<ItemInstanceState, bool> predicate)
        {
            var slotZones = new HashSet<string>(
                state.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId),
                StringComparer.Ordinal);
            return state.ItemZones.Items
                .Where(i => i.TypeId == "core.player_marker" && slotZones.Contains(i.ZoneId) && predicate(i))
                .OrderBy(i => i.ItemId, StringComparer.Ordinal)
                .ToList();
        }

        private static bool MoveItemDirect(
            GameState state,
            ItemInstanceState item,
            ZoneInstanceState destZone,
            string destSlotId,
            out string failReason)
        {
            failReason = string.Empty;
            if (state == null || item == null || destZone == null)
            {
                failReason = "null_item_or_zone";
                return false;
            }

            var oldOrder = state.ItemZones.Orders.Find(o => o.ZoneId == item.ZoneId);
            oldOrder?.ItemIds.Remove(item.ItemId);

            item.ZoneId = destZone.ZoneId;
            item.SlotId = destSlotId ?? string.Empty;

            var newOrder = state.ItemZones.Orders.Find(o => o.ZoneId == destZone.ZoneId);
            if (newOrder != null && !newOrder.ItemIds.Contains(item.ItemId))
            {
                newOrder.ItemIds.Add(item.ItemId);
            }

            var validator = new ItemZoneQuery();
            if (!validator.TryValidate(state, out failReason))
            {
                failReason = "validate:" + failReason;
                return false;
            }
            return true;
        }

        // =========================================================================
        // 统计聚合与拥挤度回归分析
        // =========================================================================

        private static WorkerProbePayload MergePayloads(IEnumerable<WorkerProbePayload> list)
        {
            var merged = new WorkerProbePayload();
            foreach (var p in list)
            {
                if (p == null) continue;
                merged.TotalSnapshots += p.TotalSnapshots;
                merged.FailedBranches += p.FailedBranches;
                merged.SkippedProbes += p.SkippedProbes;
                merged.Samples.AddRange(p.Samples);
                foreach (var kv in p.SkipReasons)
                {
                    merged.SkipReasons.TryGetValue(kv.Key, out int prev);
                    merged.SkipReasons[kv.Key] = prev + kv.Value;
                }
                foreach (var kv in p.FailedReasons)
                {
                    merged.FailedReasons.TryGetValue(kv.Key, out int prev);
                    merged.FailedReasons[kv.Key] = prev + kv.Value;
                }
            }
            return merged;
        }

        private static object BuildReport(
            Program.ResolvedModeConfig modeCfg,
            string policyId,
            string policyConfig,
            int players,
            List<int> seeds,
            HashSet<int> rounds,
            HashSet<int> actionRounds,
            HashSet<int> seats,
            List<ProbeSpec> activeProbes,
            WorkerProbePayload data,
            double elapsedSec,
            bool includeSamples)
        {
            var byProbe = data.Samples.GroupBy(s => s.ProbeId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var overallList = new List<object>();
            var byRoundDict = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            var byArDict = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);

            foreach (var spec in activeProbes)
            {
                byProbe.TryGetValue(spec.ProbeId, out var list);
                list = list ?? new List<ProbeSampleRecord>();

                ComputeStats(list.Select(x => x.UnitDeltaVP).ToList(), out double meanVp, out double seVp, out double ci95Vp);
                double rawMean = list.Count > 0 ? list.Average(x => x.RawDeltaVP) : 0.0;

                double PhaseGold(int minR, int maxR)
                {
                    var sub = list.Where(x => x.Round >= minR && x.Round <= maxR).ToList();
                    return sub.Count == 0 ? 0.0 : Math.Round(sub.Average(x => x.UnitDeltaVP) * ScoreGoldAnchor, 2);
                }

                overallList.Add(new
                {
                    spec.ProbeId,
                    spec.Group,
                    spec.UnitScale,
                    spec.Description,
                    N = list.Count,
                    RawMeanDeltaVP = Math.Round(rawMean, 4),
                    UnitMeanDeltaVP = Math.Round(meanVp, 4),
                    UnitStdErrVP = Math.Round(seVp, 4),
                    UnitCI95VP = Math.Round(ci95Vp, 4),
                    UnitGoldEquiv = Math.Round(meanVp * ScoreGoldAnchor, 2),
                    UnitCI95Gold = Math.Round(ci95Vp * ScoreGoldAnchor, 2),
                    EarlyR1R3Gold = PhaseGold(1, 3),
                    MidR4R6Gold = PhaseGold(4, 6),
                    LateR7R8Gold = PhaseGold(7, 8)
                });

                var rMap = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (int r in rounds.OrderBy(x => x))
                {
                    var sub = list.Where(x => x.Round == r).ToList();
                    ComputeStats(sub.Select(x => x.UnitDeltaVP).ToList(), out double rm, out double rse, out _);
                    rMap["R" + r] = new
                    {
                        N = sub.Count,
                        UnitMeanDeltaVP = Math.Round(rm, 6),
                        UnitStdErrVP = Math.Round(rse, 6),
                        UnitGoldEquiv = Math.Round(rm * ScoreGoldAnchor, 2),
                        UnitStdErrGold = Math.Round(rse * ScoreGoldAnchor, 2)
                    };
                }
                byRoundDict[spec.ProbeId] = rMap;

                var arMap = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (int ar in actionRounds.OrderBy(x => x))
                {
                    var sub = list.Where(x => x.ActionRound == ar).ToList();
                    ComputeStats(sub.Select(x => x.UnitDeltaVP).ToList(), out double am, out double ase, out _);
                    arMap["AR" + ar] = new
                    {
                        N = sub.Count,
                        UnitMeanDeltaVP = Math.Round(am, 6),
                        UnitStdErrVP = Math.Round(ase, 6),
                        UnitGoldEquiv = Math.Round(am * ScoreGoldAnchor, 2),
                        UnitStdErrGold = Math.Round(ase * ScoreGoldAnchor, 2)
                    };
                }
                byArDict[spec.ProbeId] = arMap;
            }

            // 拥挤度与稀缺度线性回归（金票等价 vs 场上状态变量）
            var regressions = new Dictionary<string, object>(StringComparer.Ordinal);
            AddRegression(regressions, "place_influence_vs_total_board_influences", byProbe, "effect.place_influence", s => s.TotalBoardInfluences);
            AddRegression(regressions, "place_influence_vs_cumulative_deploy_count", byProbe, "effect.place_influence", s => s.CumulativeDeployCount);
            AddRegression(regressions, "place_influence_vs_own_board_influences", byProbe, "effect.place_influence", s => s.OwnBoardInfluences);
            AddRegression(regressions, "dispatch_influence_vs_total_board_influences", byProbe, "effect.dispatch_influence", s => s.TotalBoardInfluences);
            AddRegression(regressions, "dispatch_influence_vs_cumulative_dispatch_count", byProbe, "effect.dispatch_influence", s => s.CumulativeDispatchCount);
            AddRegression(regressions, "remove_own_influence_min_vs_own_board_influences", byProbe, "cost.remove_own_influence_min", s => s.OwnBoardInfluences);
            AddRegression(regressions, "replace_influence_vs_total_board_influences", byProbe, "effect.replace_influence", s => s.TotalBoardInfluences);
            AddRegression(regressions, "discard_hand_card_min_vs_own_hand_count", byProbe, "cost.discard_hand_card_min", s => s.OwnHandCount);

            var result = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["Mode"] = modeCfg.ModeLabel,
                ["RuleModeId"] = modeCfg.RuleModeId,
                ["Expansions"] = modeCfg.Expansions,
                ["Policy"] = policyId,
                ["PolicyConfig"] = policyConfig,
                ["Players"] = players,
                ["Seeds"] = seeds,
                ["Rounds"] = rounds.OrderBy(x => x).ToList(),
                ["ActionRounds"] = actionRounds.OrderBy(x => x).ToList(),
                ["Seats"] = seats.OrderBy(x => x).ToList(),
                ["ScoreGoldAnchor"] = ScoreGoldAnchor,
                ["ElapsedSeconds"] = Math.Round(elapsedSec, 2),
                ["TotalSnapshots"] = data.TotalSnapshots,
                ["TotalSamples"] = data.Samples.Count,
                ["FailedBranches"] = data.FailedBranches,
                ["FailedReasons"] = data.FailedReasons,
                ["SkippedProbes"] = data.SkippedProbes,
                ["SkipReasons"] = data.SkipReasons,
                ["OverallSummary"] = overallList,
                ["ByRoundSummary"] = byRoundDict,
                ["ByActionRoundSummary"] = byArDict,
                ["CrowdingRegressions"] = regressions
            };
            if (includeSamples)
            {
                result["Samples"] = data.Samples;
            }
            return result;
        }

        private static void ComputeStats(List<double> values, out double mean, out double stdErr, out double ci95)
        {
            if (values == null || values.Count == 0)
            {
                mean = 0.0; stdErr = 0.0; ci95 = 0.0;
                return;
            }
            mean = values.Average();
            if (values.Count == 1)
            {
                stdErr = 0.0; ci95 = 0.0;
                return;
            }
            double sumSq = 0.0;
            foreach (double v in values)
            {
                double d = v - mean;
                sumSq += d * d;
            }
            double variance = sumSq / (values.Count - 1);
            stdErr = Math.Sqrt(variance / values.Count);
            ci95 = 1.96 * stdErr;
        }

        private static void AddRegression(
            Dictionary<string, object> target,
            string key,
            Dictionary<string, List<ProbeSampleRecord>> byProbe,
            string probeId,
            Func<ProbeSampleRecord, double> xSelector)
        {
            if (!byProbe.TryGetValue(probeId, out var list) || list.Count < 3) return;

            var xs = list.Select(xSelector).ToList();
            var ys = list.Select(s => s.UnitDeltaVP * ScoreGoldAnchor).ToList();
            double meanX = xs.Average();
            double meanY = ys.Average();

            double sxx = 0.0, sxy = 0.0, syy = 0.0;
            for (int i = 0; i < xs.Count; i++)
            {
                double dx = xs[i] - meanX;
                double dy = ys[i] - meanY;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }

            double slope = sxx > 1e-9 ? sxy / sxx : 0.0;
            double intercept = meanY - slope * meanX;
            double r2 = (sxx > 1e-9 && syy > 1e-9) ? (sxy * sxy) / (sxx * syy) : 0.0;

            // 低/中/高三分位桶均价，直观展示拥挤度变化
            var ordered = list.Select(s => (X: xSelector(s), Gold: s.UnitDeltaVP * ScoreGoldAnchor))
                .OrderBy(p => p.X).ToList();
            int n = ordered.Count;
            int t1 = Math.Max(1, n / 3);
            int t2 = Math.Max(t1 + 1, (2 * n) / 3);
            var low = ordered.Take(t1).ToList();
            var mid = ordered.Skip(t1).Take(Math.Max(1, t2 - t1)).ToList();
            var high = ordered.Skip(t2).ToList();

            target[key] = new
            {
                N = n,
                XMin = Math.Round(ordered.First().X, 1),
                XMax = Math.Round(ordered.Last().X, 1),
                InterceptGold = Math.Round(intercept, 3),
                SlopeGoldPerUnitX = Math.Round(slope, 4),
                R2 = Math.Round(r2, 4),
                LowBucket = low.Count > 0 ? new { XAvg = Math.Round(low.Average(p => p.X), 1), GoldAvg = Math.Round(low.Average(p => p.Gold), 2), N = low.Count } : null,
                MidBucket = mid.Count > 0 ? new { XAvg = Math.Round(mid.Average(p => p.X), 1), GoldAvg = Math.Round(mid.Average(p => p.Gold), 2), N = mid.Count } : null,
                HighBucket = high.Count > 0 ? new { XAvg = Math.Round(high.Average(p => p.X), 1), GoldAvg = Math.Round(high.Average(p => p.Gold), 2), N = high.Count } : null
            };
        }

        private static List<int> GenerateDistinctRandomSeeds(int count)
        {
            var set = new HashSet<int>();
            var list = new List<int>(count);
            while (list.Count < count)
            {
                int s = RandomNumberGenerator.GetInt32(100000, 99999999);
                if (set.Add(s)) list.Add(s);
            }
            return list;
        }

        private static List<int> ParseIntList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new List<int>();
            return raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
                .ToList();
        }
    }
}
