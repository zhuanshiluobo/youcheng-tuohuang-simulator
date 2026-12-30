using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Observation;
using YC.AI.Policies;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace NoMadCity.AiSim
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            string cmd = args[0].Trim().ToLowerInvariant();
            var opts = ParseArgs(args.Skip(1).ToArray());

            switch (cmd)
            {
                case "check-content":
                    return RunCheckContent(opts);
                case "benchmark":
                    return RunBenchmark(opts);
                case "verify-headless":
                    return RunVerifyHeadless(opts);
                case "replay":
                    return RunReplay(opts);
                case "duel":
                    return RunDuel(opts);
                case "gauntlet":
                    return RunGauntlet(opts);
                case "quiz":
                    return RunQuiz(opts);
                case "probe-values":
                {
                    if (!TryResolveExplicitConfigPath(opts, "policy-config", out _, out string probeCfgErr))
                    {
                        Console.Error.WriteLine(probeCfgErr);
                        return 1;
                    }
                    return ValueProbeRunner.Run(opts);
                }
                case "self-test":
                    return AiSelfTestRunner.Run(opts);
                case "refactor-test":
                    return RefactorAcceptanceTests.Run(opts);
                case "audit-architecture":
                {
                    if (!TryResolveExplicitConfigPath(opts, "policy-config", out string auditCfg, out string auditCfgErr))
                    {
                        Console.Error.WriteLine(auditCfgErr);
                        return 1;
                    }
                    return ArchitectureAudit.Run(auditCfg, GetBool(opts, "assert"));
                }
                case "audit-actions":
                    return RunAuditActions(opts);
                case "export-profiles":
                {
                    string outPath = GetStr(opts, "out", "profiles.json");
                    File.WriteAllText(outPath, JsonConvert.SerializeObject(
                        ValueProfileFactory.CreateDefault(),
                        Formatting.Indented,
                        new Newtonsoft.Json.Converters.StringEnumConverter()));
                    return 0;
                }
                case "export-param-manifest":
                {
                    string outPath = GetStr(opts, "out", "param_manifest.json");
                    File.WriteAllText(outPath, JsonConvert.SerializeObject(
                        BotConfigResolver.ExportParameterManifest(),
                        Formatting.Indented,
                        new Newtonsoft.Json.Converters.StringEnumConverter()));
                    return 0;
                }
                default:
                    Console.Error.WriteLine("Unknown command: " + cmd);
                    PrintUsage();
                    return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("NoMadCity.AiSim commands:");
            Console.WriteLine("  check-content [--content <dir>]");
            Console.WriteLine("  benchmark [--games 12] [--seeds 1001,1002] [--parallel 4] [--in-process] [--players 4] [--mode core|enterprise|standard|entrepreneur] [--expansions core,enterprise] [--policy random_baseline|easy|normal|hard] [--policy-config <json>] [--seed 1001] [--out <json>]");
            Console.WriteLine("  verify-headless [--seed 2026] [--players 4] [--mode core|enterprise|standard|entrepreneur] [--expansions ...] [--verbose]");
            Console.WriteLine("  replay --save <path-to-save.json>");
            Console.WriteLine("  duel --candidate <policy-id> [--candidate-config <json>] [--baseline <policy-id>] [--mode core|enterprise|standard|entrepreneur] [--expansions ...] [--seeds 101,102,103] [--rotations 4] [--parallel 4] [--in-process] [--out <json>]");
            Console.WriteLine("  gauntlet --candidate <policy-id> [--candidate-config <json>] [--mode ...] [--expansions ...] [--seeds 201,202] [--parallel 4] [--in-process] [--out <json>]");
            Console.WriteLine("  quiz [--file tools/ai/benchmarks/key_positions.json] [--policy hard]");
            Console.WriteLine("  audit-architecture [--policy-config infected-bundle.json] [--assert]");
            Console.WriteLine("  export-param-manifest [--out param_manifest.json]");
            Console.WriteLine("  refactor-test");
            Console.WriteLine("  self-test");
            Console.WriteLine("  probe-values [--mode core|enterprise|enterprise_infected|entrepreneur] [--policy hard_mix] [--policy-config <json>] [--seeds 1001,1002] [--rounds 1,2,3,4,5,6,7,8] [--action-rounds 1,2] [--seats 1] [--probes all|...] [--parallel 4] [--out <json>]");
        }

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
                string key = args[i].Substring(2);
                string value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i]
                    : "true";
                dict[key] = value;
            }
            return dict;
        }

        internal static int GetInt(Dictionary<string, string> opts, string key, int def)
            => opts.TryGetValue(key, out string v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : def;

        internal static bool GetBool(Dictionary<string, string> opts, string key)
            => opts.TryGetValue(key, out string v) && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1");

        internal static string GetStr(Dictionary<string, string> opts, string key, string def)
            => opts.TryGetValue(key, out string v) && !string.IsNullOrWhiteSpace(v) ? v : def;

        internal static bool TryResolveExplicitConfigPath(Dictionary<string, string> opts, string key, out string resolvedPath, out string error)
        {
            resolvedPath = null;
            error = null;
            if (!opts.TryGetValue(key, out string raw))
            {
                return true;
            }
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = $"Explicit --{key} path must not be empty.";
                return false;
            }
            if (!File.Exists(raw))
            {
                error = $"Explicit --{key} file not found: {raw}";
                return false;
            }
            resolvedPath = Path.GetFullPath(raw);
            return true;
        }

        internal static string ResolveContentRoot(Dictionary<string, string> opts)
        {
            string explicitRoot = GetStr(opts, "content", null);
            return !string.IsNullOrWhiteSpace(explicitRoot)
                ? Path.GetFullPath(explicitRoot)
                : HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
        }

        internal sealed class ResolvedModeConfig
        {
            public string ModeLabel;
            public string RuleModeId;
            public List<string> Expansions;
        }

        internal static ResolvedModeConfig ResolveModeConfig(Dictionary<string, string> opts, string defaultMode = "entrepreneur")
        {
            string rawMode = GetStr(opts, "mode", defaultMode).Trim().ToLowerInvariant();
            string rawExps = GetStr(opts, "expansions", null);

            string ruleModeId;
            List<string> defaultExps;
            switch (rawMode)
            {
                case "core":
                    ruleModeId = "standard";
                    defaultExps = new List<string> { "core" };
                    break;
                case "enterprise":
                    ruleModeId = "standard";
                    defaultExps = new List<string> { "core", "enterprise" };
                    break;
                case "standard":
                case "enterprise_infected":
                case "infected":
                    ruleModeId = "standard";
                    defaultExps = new List<string> { "core", "enterprise", "infected" };
                    break;
                case "entrepreneur":
                    ruleModeId = "entrepreneur";
                    defaultExps = new List<string> { "core", "enterprise", "infected" };
                    break;
                default:
                    throw new ArgumentException($"Unsupported --mode '{rawMode}'. Expected: core | enterprise | standard | enterprise_infected | entrepreneur.");
            }

            List<string> expansions = defaultExps;
            if (!string.IsNullOrWhiteSpace(rawExps))
            {
                expansions = rawExps.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim().ToLowerInvariant())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (!expansions.Contains("core")) expansions.Insert(0, "core");
            }

            return new ResolvedModeConfig
            {
                ModeLabel = rawMode,
                RuleModeId = ruleModeId,
                Expansions = expansions
            };
        }

        internal static IBotPolicy CreatePolicy(string policyId, IMapQueryService mapQuery, string configPath = null)
        {
            if (!string.IsNullOrWhiteSpace(configPath))
            {
                if (!File.Exists(configPath))
                    throw new FileNotFoundException($"Explicit --policy-config file not found: {configPath}", configPath);
                var bundle = BotConfigResolver.LoadBundleFromJson(File.ReadAllText(configPath));
                return new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, bundle.DifficultyId ?? "tuned");
            }

            switch ((policyId ?? "random_baseline").Trim().ToLowerInvariant())
            {
                case "random_baseline":
                case "random":
                    return new RandomBaselinePolicy();

                case "fixed_ref_price":
                    return new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateFixedReferenceBaseline(), new TacticalScoringOptions
                    {
                        EnableConversionCurve = false,
                        EnableLocalSpatialEval = false,
                        EnableOneStepStyleEval = false,
                        EnableConditionPairEval = false,
                        EnableEndgameRoundingEval = false,
                        EnableStrategicBonus = false,
                        EnableRelationBonus = false
                    }, "fixed_ref_price");

                case "conversion_local":
                    return new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions
                    {
                        EnableConversionCurve = true,
                        EnableLocalSpatialEval = true,
                        EnableOneStepStyleEval = true,
                        EnableConditionPairEval = true,
                        EnableEndgameRoundingEval = false,
                        EnableStrategicBonus = false,
                        EnableRelationBonus = false
                    }, "conversion_local");

                case "with_strategic":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Neutral, mapQuery);

                case "with_ledger":
                case "hard":
                case "hard_auto":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, mapQuery);

                case "hard_balanced":
                    return BotDifficultyCatalog.CreateHardPresetPolicy(BotHardModelPresetId.Balanced, BotRouteStrategyId.Auto, mapQuery);

                case "hard_aggressive":
                    return BotDifficultyCatalog.CreateHardPresetPolicy(BotHardModelPresetId.Aggressive, BotRouteStrategyId.Auto, mapQuery);

                case "hard_farming":
                    return BotDifficultyCatalog.CreateHardPresetPolicy(BotHardModelPresetId.Farming, BotRouteStrategyId.Auto, mapQuery);

                case "hard_redzone":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.RedZone, mapQuery);

                case "hard_camp":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Camp, mapQuery);

                case "hard_vindictive":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Vindictive, BotRouteStrategyId.RedZone, mapQuery);

                case "normal":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Normal, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, mapQuery);

                case "easy":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Easy, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, mapQuery);

                default:
                    throw new ArgumentException("Unknown policy id: " + policyId);
            }
        }

        private static ProcessStartInfo BuildSelfProcessStartInfo(IEnumerable<string> childArgs)
        {
            string procPath = Environment.ProcessPath;
            string entryDll = Assembly.GetExecutingAssembly().Location;
            bool runningUnderDotnetHost = !string.IsNullOrEmpty(procPath) &&
                Path.GetFileNameWithoutExtension(procPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

            var psi = new ProcessStartInfo
            {
                FileName = !string.IsNullOrEmpty(procPath) ? procPath : "dotnet",
                WorkingDirectory = Directory.GetCurrentDirectory(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (runningUnderDotnetHost || string.IsNullOrEmpty(procPath))
            {
                psi.ArgumentList.Add(entryDll);
            }
            foreach (string a in childArgs)
            {
                psi.ArgumentList.Add(a);
            }
            return psi;
        }

        internal static List<T> RunMultiProcessWorkers<T>(
            string subcommand,
            IReadOnlyList<string> commonArgs,
            int workerCount,
            Func<int, string, List<string>> buildSliceArgs,
            Func<string, List<T>> parseWorkerOutput)
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "nomad_aisim_mp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                var tasks = new List<Task<List<T>>>(workerCount);
                for (int w = 0; w < workerCount; w++)
                {
                    int workerIndex = w;
                    string workerOut = Path.Combine(tmpDir, $"worker_{workerIndex}.json");
                    var args = new List<string> { subcommand };
                    args.AddRange(commonArgs);
                    args.Add("--in-process");
                    args.Add("--parallel");
                    args.Add("1");
                    args.Add("--out");
                    args.Add(workerOut);
                    args.AddRange(buildSliceArgs(workerIndex, tmpDir));

                    tasks.Add(Task.Run(() =>
                    {
                        var psi = BuildSelfProcessStartInfo(args);
                        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to spawn worker process.");
                        var errTask = proc.StandardError.ReadToEndAsync();
                        var outTask = proc.StandardOutput.ReadToEndAsync();
                        proc.WaitForExit();
                        string err = errTask.GetAwaiter().GetResult();
                        string stdOut = outTask.GetAwaiter().GetResult();
                        if (!string.IsNullOrWhiteSpace(err))
                        {
                            lock (Console.Error)
                            {
                                Console.Error.Write(err);
                            }
                        }
                        if (!File.Exists(workerOut))
                        {
                            throw new InvalidOperationException($"Worker {workerIndex} exited with code {proc.ExitCode} without output.\nSTDERR:\n{err}\nSTDOUT:\n{stdOut}");
                        }
                        return parseWorkerOutput(workerOut);
                    }));
                }

                Task.WaitAll(tasks.ToArray());
                return tasks.SelectMany(t => t.Result).ToList();
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); }
                catch { }
            }
        }

        private static int RunCheckContent(Dictionary<string, string> opts)
        {
            string contentRoot = ResolveContentRoot(opts);
            var pack = ExternalContentPack.Load(contentRoot);
            var bindings = LuaCardValuationRegistry.BuildBuiltinBindings();
            var issues = LuaCardValuationRegistry.ValidateScriptHashes(bindings, contentRoot);

            var result = new
            {
                ContentRoot = contentRoot,
                PackId = pack.PackId,
                SchemaVersion = pack.SchemaVersion,
                ContentHash = pack.ContentHash,
                LuaValuationBindings = bindings.Count,
                LuaValuationIssues = issues,
                Passed = issues.Count == 0
            };
            Console.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
            return issues.Count == 0 ? 0 : 2;
        }

        private static int RunBenchmark(Dictionary<string, string> opts)
        {
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            int players = GetInt(opts, "players", 4);
            var modeCfg = ResolveModeConfig(opts, "entrepreneur");
            string policyId = GetStr(opts, "policy", "random_baseline");
            if (!TryResolveExplicitConfigPath(opts, "policy-config", out string policyConfig, out string policyCfgErr))
            {
                Console.Error.WriteLine(policyCfgErr);
                return 1;
            }
            string seatConfigsRaw = GetStr(opts, "seat-configs", null);
            if (opts.ContainsKey("seat-configs") && string.IsNullOrWhiteSpace(seatConfigsRaw))
            {
                Console.Error.WriteLine("Explicit --seat-configs must not be empty.");
                return 1;
            }
            List<string> seatConfigSpecs = !string.IsNullOrWhiteSpace(seatConfigsRaw)
                ? seatConfigsRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList()
                : null;
            if (seatConfigSpecs != null && seatConfigSpecs.Count != players)
            {
                throw new ArgumentException($"--seat-configs 数量 ({seatConfigSpecs.Count}) 必须等于 --players ({players})。");
            }
            int maxCmds = GetInt(opts, "max-commands", 3000);
            bool verbose = GetBool(opts, "verbose");
            bool inProcess = GetBool(opts, "in-process");
            bool traceSeatFeatures = GetBool(opts, "trace-seat-features") ||
                                     string.Equals(Environment.GetEnvironmentVariable("NOMADCITY_TRACE_SEAT_FEATURES"), "1", StringComparison.Ordinal);
            string outPath = GetStr(opts, "out", null);
            string contentRoot = ResolveContentRoot(opts);

            List<int> seeds;
            string seedsRaw = GetStr(opts, "seeds", null);
            int randomSeedCount = GetInt(opts, "random-seeds", 0);
            if (randomSeedCount > 0)
            {
                var set = new HashSet<int>();
                seeds = new List<int>(randomSeedCount);
                while (seeds.Count < randomSeedCount)
                {
                    int s = RandomNumberGenerator.GetInt32(100000, 99999999);
                    if (set.Add(s)) seeds.Add(s);
                }
            }
            else if (!string.IsNullOrWhiteSpace(seedsRaw))
            {
                seeds = seedsRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
                    .ToList();
            }
            else
            {
                int games = Math.Max(1, GetInt(opts, "games", 12));
                int baseSeed = GetInt(opts, "seed", 1001);
                seeds = Enumerable.Range(0, games).Select(i => baseSeed + i).ToList();
            }

            var totalSw = Stopwatch.StartNew();
            List<BenchmarkGameOutcome> list;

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
                    "--max-commands", maxCmds.ToString(CultureInfo.InvariantCulture),
                    "--content", contentRoot
                };
                if (!string.IsNullOrWhiteSpace(policyConfig))
                {
                    commonArgs.Add("--policy-config");
                    commonArgs.Add(Path.GetFullPath(policyConfig));
                }
                if (seatConfigSpecs != null)
                {
                    commonArgs.Add("--seat-configs");
                    commonArgs.Add(string.Join(",", seatConfigSpecs.Select(s => File.Exists(s) ? Path.GetFullPath(s) : s)));
                }
                if (verbose) commonArgs.Add("--verbose");
                if (traceSeatFeatures) commonArgs.Add("--trace-seat-features");

                list = RunMultiProcessWorkers(
                    "benchmark",
                    commonArgs,
                    workerCount,
                    (w, _) => new List<string> { "--seeds", string.Join(",", buckets[w]) },
                    path => JObject.Parse(File.ReadAllText(path))["GamesDetail"]?.ToObject<List<BenchmarkGameOutcome>>() ?? new List<BenchmarkGameOutcome>());
            }
            else
            {
                var threadPack = new ThreadLocal<ExternalContentPack>(() => ExternalContentPack.Load(contentRoot));
                var outcomes = new ConcurrentBag<BenchmarkGameOutcome>();

                Parallel.ForEach(seeds, new ParallelOptions { MaxDegreeOfParallelism = parallel }, seed =>
                {
                    var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                    {
                        ContentRoot = contentRoot,
                        PreloadedPack = threadPack.Value,
                        PlayerCount = players,
                        RuleModeId = modeCfg.RuleModeId,
                        EnabledExpansionIds = new List<string>(modeCfg.Expansions),
                        ExplicitSeed = seed,
                        GameId = $"bench-{modeCfg.ModeLabel}-{players}-{seed}",
                        FastMode = true,
                        FullValidationMode = false
                    });

                    var coordinator = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
                    coordinator.TrackOverlayAccess = traceSeatFeatures;
                    var seatCommandKinds = traceSeatFeatures ? new Dictionary<int, Dictionary<string, int>>() : null;
                    Dictionary<string, IBotPolicy> perGamePolicyCache = null;
                    if (seatConfigSpecs != null)
                    {
                        perGamePolicyCache = new Dictionary<string, IBotPolicy>(StringComparer.Ordinal);
                    }
                    bool useMixedRoutes = seatConfigSpecs == null &&
                                          string.IsNullOrWhiteSpace(policyConfig) &&
                                          string.Equals(policyId, "hard_mix", StringComparison.OrdinalIgnoreCase);
                    var assignedRoutes = useMixedRoutes ? BotDifficultyCatalog.AssignRoutesForBots(players, seed) : null;
                    var sharedPolicy = (seatConfigSpecs != null || useMixedRoutes) ? null : CreatePolicy(policyId, headless.MapQuery, policyConfig);
                    var stepSw = Stopwatch.StartNew();
                    int stepCounter = 0;
                    int lastRev = 0;
                    string lastCmdSummary = "none";
                    headless.Session.CommandCommitted += (cmd, round, rev) =>
                    {
                        int curStep = System.Threading.Interlocked.Increment(ref stepCounter);
                        System.Threading.Volatile.Write(ref lastRev, rev);
                        string opts = cmd.OptionIds != null && cmd.OptionIds.Count > 0
                            ? string.Join(",", cmd.OptionIds.Take(2))
                            : string.Empty;
                        string summary = $"R{round} {headless.Session.State?.Phase} P{cmd.PlayerId} {cmd.Kind} {opts} rev={rev}";
                        System.Threading.Volatile.Write(ref lastCmdSummary, summary);
                        if (seatCommandKinds != null)
                        {
                            if (!seatCommandKinds.TryGetValue(cmd.PlayerId, out var kindCounts))
                            {
                                kindCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                                seatCommandKinds[cmd.PlayerId] = kindCounts;
                            }
                            string kindKey = cmd.Kind.ToString();
                            kindCounts[kindKey] = kindCounts.TryGetValue(kindKey, out int kc) ? kc + 1 : 1;
                        }
                        if (verbose && (curStep <= 20 || curStep % 50 == 0))
                        {
                            Console.Error.WriteLine($"  [Seed {seed} Step {curStep}] t={stepSw.Elapsed.TotalSeconds:F2}s {summary}");
                        }
                        else if (curStep >= 1200 && curStep % 200 == 0)
                        {
                            Console.Error.WriteLine($"  [HIGH-STEP s={seed} Step {curStep}] t={stepSw.Elapsed.TotalSeconds:F1}s {summary}");
                            Console.Error.Flush();
                        }
                    };
                    for (int p = 1; p <= players; p++)
                    {
                        IBotPolicy seatPolicy;
                        if (seatConfigSpecs != null)
                        {
                            string spec = seatConfigSpecs[p - 1];
                            if (!perGamePolicyCache.TryGetValue(spec, out seatPolicy))
                            {
                                seatPolicy = File.Exists(spec)
                                    ? CreatePolicy(policyId, headless.MapQuery, spec)
                                    : CreatePolicy(spec, headless.MapQuery, null);
                                perGamePolicyCache[spec] = seatPolicy;
                            }
                        }
                        else if (useMixedRoutes)
                        {
                            seatPolicy = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, assignedRoutes[p - 1], headless.MapQuery);
                        }
                        else
                        {
                            seatPolicy = sharedPolicy;
                        }
                        coordinator.RegisterBotSeat(p, seatPolicy, seed * 31 + p, headless.Session.State.GameId);
                    }

                    using var slowWatchdog = new System.Threading.Timer(_ =>
                    {
                        try
                        {
                            var curSt = headless.Session?.State;
                            int curSteps = System.Threading.Volatile.Read(ref stepCounter);
                            int curRev = System.Threading.Volatile.Read(ref lastRev);
                            string lastCmd = System.Threading.Volatile.Read(ref lastCmdSummary);
                            string openDesc = string.Empty;
                            try
                            {
                                var reqs = curSt?.EffectRuntime?.InteractionRequests;
                                if (reqs != null)
                                {
                                    var openList = new List<string>();
                                    int cnt = reqs.Count;
                                    for (int ri = 0; ri < cnt && openList.Count < 4; ri++)
                                    {
                                        var q = reqs[ri];
                                        if (q != null && q.Status == "open")
                                            openList.Add($"{q.Kind}:P{q.AnsweringPlayerId}");
                                    }
                                    openDesc = string.Join("|", openList);
                                }
                            }
                            catch (Exception ex)
                            {
                                openDesc = "diag_race:" + ex.GetType().Name;
                            }
                            Console.Error.WriteLine(
                                $"  [SLOW-WATCHDOG s={seed}] t={stepSw.Elapsed.TotalSeconds:F1}s steps={curSteps} " +
                                $"R{curSt?.Round} {curSt?.Phase} cur=P{curSt?.CurrentPlayerId} rev={curRev} " +
                                $"open=[{openDesc}] last={lastCmd}");
                            Console.Error.Flush();
                        }
                        catch
                        {
                            // 诊断看门狗绝不干扰正常对局执行
                        }
                    }, null, dueTime: 240_000, period: 60_000);
                    var rep = coordinator.RunHeadlessEpisode(headless.Session, seed, maxCommands: maxCmds);
                    slowWatchdog.Dispose();
                    var st = headless.Session.State;
                    if (!rep.Succeeded && st?.EffectRuntime != null)
                    {
                        var rt = st.EffectRuntime;
                        var nodeById = rt.EffectNodes.Where(n => n != null && !string.IsNullOrEmpty(n.EffectId))
                            .ToDictionary(n => n.EffectId, n => n, StringComparer.Ordinal);
                        var uncompletedCleanups = rt.MainNodes
                            .Where(m => m != null && m.RoundNumber == st.Round && m.NodeTypeId == RoundMainlineNodeTypeIds.PlayerCleanupWindow && m.Status != EffectNodeStatus.Completed)
                            .Select(m => $"P{m.PlayerId}:{m.Status}")
                            .ToList();
                        var obligations = rt.CleanupObligations
                            .Where(o => o != null && o.DueRound <= st.Round && o.Status != "completed")
                            .Select(o => $"{o.ObligationId}:P{o.PlayerId}:R{o.DueRound}:{o.Status}:inv={o.InvokeEffectId}")
                            .ToList();
                        var unsealedBatches = rt.InfluenceDepartureBatches
                            .Where(b => b != null && !b.Sealed)
                            .Select(b =>
                            {
                                nodeById.TryGetValue(b.OwnerEffectId ?? string.Empty, out var ownerNode);
                                return $"{b.BatchId}:owner={b.OwnerEffectId}:prod={b.ProducerSteps.Count}/fin={b.FinishedSteps.Count}:ownerStatus={ownerNode?.Status}:{ownerNode?.FailureReason}";
                            })
                            .ToList();
                        var deferred = rt.DeferredResponses
                            .Where(d => d != null && (d.Status == YC.Domain.Effects.DeferredResponseStatus.Pending || d.Status == YC.Domain.Effects.DeferredResponseStatus.Queued))
                            .Select(d =>
                            {
                                nodeById.TryGetValue(d.ResponseRootEffectId ?? string.Empty, out var rootNode);
                                return $"{d.DeferredResponseId}:{d.Kind}:{d.AbilityId}:P{d.AnsweringPlayerId}:{d.Status}:rootStatus={rootNode?.Status}";
                            })
                            .ToList();
                        var actions = rt.AbilityActionInvocations
                            .Where(a => a != null && a.Phase != "completed")
                            .Select(a =>
                            {
                                nodeById.TryGetValue(a.OwnerEffectId ?? string.Empty, out var ownerNode);
                                return $"{a.InvocationId}:{a.ActionId}:P{a.SourceRef?.AuthorizedPlayerId}:phase={a.Phase}:out={a.Outcome}:ownerStatus={ownerNode?.Status}:{ownerNode?.FailureReason}";
                            })
                            .ToList();
                        var cleanupRoots = new HashSet<string>(rt.MainNodes
                            .Where(m => m != null && m.RoundNumber == st.Round && m.NodeTypeId == RoundMainlineNodeTypeIds.PlayerCleanupWindow && !string.IsNullOrEmpty(m.ExecutionEffectId))
                            .Select(m => m.ExecutionEffectId), StringComparer.Ordinal);
                        bool IsDescOfCleanup(EffectNodeRuntimeState n)
                        {
                            var cur = n;
                            var vis = new HashSet<string>(StringComparer.Ordinal);
                            while (cur != null && !string.IsNullOrEmpty(cur.ParentEffectId) && vis.Add(cur.EffectId))
                            {
                                if (cleanupRoots.Contains(cur.ParentEffectId)) return true;
                                nodeById.TryGetValue(cur.ParentEffectId, out cur);
                            }
                            return false;
                        }
                        var nonTermCleanupNodes = rt.EffectNodes
                            .Where(n => n != null && n.Status != EffectNodeStatus.Completed && n.Status != EffectNodeStatus.Failed && IsDescOfCleanup(n))
                            .Select(n => $"{n.EffectId}:{n.EffectTypeId}:{n.Status}:{n.FlowStage}")
                            .ToList();
                        rep.FailureReason += $"[barrier=cleanups({string.Join("|", uncompletedCleanups)});obligations({string.Join("|", obligations)});batches({string.Join("|", unsealedBatches)});deferred({string.Join("|", deferred)});actions({string.Join("|", actions)});nonTermCleanup({string.Join("|", nonTermCleanupNodes)})]";
                        if (verbose)
                        {
                            YC.Domain.Rules.OperationWindowService.TryValidate(st, out string owDiag);
                            Console.Error.WriteLine($"[FAIL-DIAG s={seed}] OwDiag={owDiag} LastFault={rt.LastFaultCode}:{rt.LastFaultMessage}");
                            foreach (var q in rt.InteractionRequests.Where(r => r != null && r.Status == "open"))
                            {
                                nodeById.TryGetValue(q.OwnerEffectId ?? "", out var onode);
                                string payStr = onode?.Payment == null ? "" :
                                    $" pay(v={onode.Payment.PaymentProtocolVersion},canSub={onode.Payment.AllowsSubstitution},cost={onode.Payment.PaymentCost?.GoldVoucher}/{onode.Payment.PaymentCost?.Originium}/{onode.Payment.PaymentCost?.OriginiumShard}/{onode.Payment.PaymentCost?.Iron}/{onode.Payment.PaymentCost?.PureOriginium},drafts={onode.Payment.SourceDrafts?.Count})";
                                string qJson = "";
                                if (onode?.Payment?.PaymentProtocolVersion == 2 && q.AnsweringPlayerId > 0)
                                {
                                    try { qJson = JsonConvert.SerializeObject(YC.Domain.Effects.ResourcePaymentDraftHost.QuerySources(st, headless.EffectRegistry, onode).Sources); }
                                    catch (Exception ex) { qJson = "err:" + ex.Message; }
                                }
                                Console.Error.WriteLine($"  OPEN {q.Kind} id={q.GetStableInteractionId()} p={q.AnsweringPlayerId} owner={q.OwnerEffectId}({onode?.EffectTypeId}:{onode?.FlowStage}){payStr} pp={JsonConvert.SerializeObject(q.PromptParameters)} sources={qJson}");
                            }
                            foreach (var w in rt.OperationWindows.Where(w => w != null && w.Lifecycle == OperationWindowLifecycle.Open))
                            {
                                Console.Error.WriteLine($"  WIN id={w.OperationWindowId} kind={w.WindowKind} main={w.SourceMainNodeId} src={w.SourceEffectId} parent={w.ParentOperationWindowId} auth=[{string.Join(",", w.AuthorizedPlayerIds)}] avail=[{string.Join(",", w.AvailablePlayerIds)}] gen={w.WindowGeneration}");
                            }
                            foreach (var dr in rt.DeferredResponses.Where(d => d != null && d.Status == YC.Domain.Effects.DeferredResponseStatus.Pending))
                            {
                                nodeById.TryGetValue(dr.ResponseRootEffectId ?? "", out var rn);
                                Console.Error.WriteLine($"  DEFERRED id={dr.DeferredResponseId} ability={dr.AbilityId} p={dr.AnsweringPlayerId} bypass={dr.IsBypass} originWin={dr.OriginMainOperationWindowId} mainP={dr.MainWindowPlayerIdAtCreation} rootCtxWin={rn?.OperationContext?.OperationWindowId} rootCtxOrig={rn?.OperationContext?.OriginMainOperationWindowId} rootCtxMainP={rn?.OperationContext?.MainWindowPlayerIdAtCreation} rootCtxSrcMain={rn?.OperationContext?.SourceMainNodeId}");
                            }
                            foreach (var fn in rt.EffectNodes.Where(n => n != null && (n.Status == EffectNodeStatus.Failed || n.Status == EffectNodeStatus.Faulted)).TakeLast(8))
                            {
                                Console.Error.WriteLine($"  FAILNODE id={fn.EffectId} type={fn.EffectTypeId} p={fn.PlayerId} parent={fn.ParentEffectId} status={fn.Status} reason={fn.FailureReason}");
                            }
                        }
                    }
                    var gameOut = new BenchmarkGameOutcome
                    {
                        Seed = seed,
                        Succeeded = rep.Succeeded,
                        FailureReason = rep.FailureReason,
                        CompletedRounds = rep.Episode.CompletedRounds,
                        TotalCommands = rep.Episode.TotalCommands,
                        ElapsedSeconds = Math.Round(rep.Episode.ElapsedSeconds, 3),
                        FullValuations = rep.Episode.FullValuationCount,
                        PartialValuations = rep.Episode.PartialValuationCount,
                        UncoveredValuations = rep.Episode.UncoveredValuationCount,
                        FallbackCount = rep.Episode.FallbackCount,
                        WinnerPlayerIds = new List<int>(rep.Episode.WinnerPlayerIds)
                    };

                    var entProj = YC.Domain.Rules.EntrepreneurContent.Project(st, GameStateViewer.Spectator);
                    var entByPlayer = (entProj?.Players ?? new List<YC.Domain.Rules.EntrepreneurPlayerView>())
                        .ToDictionary(p => p.PlayerId, p => p.DefinitionId ?? string.Empty);
                    var specView = GameStateViewProjector.ProjectForSpectator(st);
                    if (specView?.ItemZones?.Zones != null && specView.ItemZones.Items != null)
                    {
                        var dispZoneIds = new HashSet<string>(
                            specView.ItemZones.Zones
                                .Where(z => z?.Zone != null && z.Zone.TemplateId == "core.zone.enterprise_display")
                                .Select(z => z.Zone.ZoneId),
                            StringComparer.Ordinal);
                        gameOut.PublicEnterprises = specView.ItemZones.Items
                            .Where(it => it != null && dispZoneIds.Contains(it.ZoneId) && !string.IsNullOrEmpty(it.DefinitionId))
                            .Select(it => it.DefinitionId)
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(x => x, StringComparer.Ordinal)
                            .ToList();
                    }

                    foreach (var pl in st.Players)
                    {
                        var fs = st.FinalScoring?.PlayerScores?.FirstOrDefault(x => x.PlayerId == pl.PlayerId);
                        entByPlayer.TryGetValue(pl.PlayerId, out string entId);
                        var seatEnts = specView != null
                            ? YC.AI.Valuation.EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(specView, pl.PlayerId)
                                .Select(e => $"{e.DefId}:{e.Level}")
                                .ToList()
                            : new List<string>();
                        var seatRow = new SeatScoreBreakdown
                        {
                            PlayerId = pl.PlayerId,
                            EntrepreneurId = entId ?? string.Empty,
                            Enterprises = seatEnts,
                            TotalScore = fs != null ? fs.TotalScore : pl.Score,
                            BaseScore = fs?.BaseScore ?? 0,
                            RegionScore = fs?.RegionScore ?? 0,
                            ResourceScore = fs?.ResourceScore ?? 0,
                            FacilityScore = fs?.FacilityScore ?? 0,
                            CityStyleScore = fs?.CityStyleScore ?? 0,
                            GoldVoucher = pl.Resources.GoldVoucher,
                            PureOriginium = pl.Resources.PureOriginium,
                            FacilitiesBuilt = st.Map.Facilities.Count(f => f.PlayerId == pl.PlayerId),
                            DeclaredStyles = pl.DeclaredCityStyles.Count
                        };
                        if (traceSeatFeatures)
                        {
                            var access = coordinator.Seats.TryGetValue(pl.PlayerId, out var seatRt) ? seatRt.OverlayAccess : null;
                            seatRow.OverlayAccess = access != null
                                ? access.OrderBy(x => x, StringComparer.Ordinal).ToList()
                                : new List<string>();
                            seatRow.OfferedEnterprises = seatRow.OverlayAccess
                                .Where(x => x.StartsWith("offer:", StringComparison.Ordinal))
                                .Select(x => x.Substring(6))
                                .ToList();
                            seatRow.DeclaredCityStyleIds = pl.DeclaredCityStyles
                                .Where(d => d != null && !string.IsNullOrEmpty(d.CityStyleId))
                                .Select(d => d.CityStyleId)
                                .ToList();
                            seatRow.CommandKindCounts = seatCommandKinds != null && seatCommandKinds.TryGetValue(pl.PlayerId, out var kc2)
                                ? new SortedDictionary<string, int>(kc2, StringComparer.Ordinal)
                                : new SortedDictionary<string, int>(StringComparer.Ordinal);
                        }
                        gameOut.Players.Add(seatRow);
                    }

                    outcomes.Add(gameOut);
                });

                list = outcomes.ToList();
            }

            totalSw.Stop();
            list = list.OrderBy(r => r.Seed).ToList();
            var ok = list.Where(r => r.Succeeded).ToList();
            var durations = list.Select(r => r.ElapsedSeconds * 1000.0).OrderBy(x => x).ToList();
            double p50 = durations.Count > 0 ? durations[durations.Count / 2] : 0;
            double p95 = durations.Count > 0 ? durations[(int)Math.Min(durations.Count - 1, Math.Floor(durations.Count * 0.95))] : 0;

            var allSeats = ok.SelectMany(g => g.Players).ToList();
            var allScores = allSeats.Select(p => p.TotalScore).OrderBy(x => x).ToList();
            var winnerScores = ok.Where(g => g.Players.Count > 0).Select(g => g.Players.Max(p => p.TotalScore)).ToList();
            var lowestScores = ok.Where(g => g.Players.Count > 0).Select(g => g.Players.Min(p => p.TotalScore)).ToList();
            double MedianInt(List<int> sorted) => sorted.Count == 0 ? 0.0 : (sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0);
            double AvgSeat(Func<SeatScoreBreakdown, double> sel) => allSeats.Count == 0 ? 0.0 : Math.Round(allSeats.Average(sel), 2);

            long totalVals = ok.Sum(m => (long)m.FullValuations + m.PartialValuations + m.UncoveredValuations);
            long totalCmds = ok.Sum(m => (long)m.TotalCommands);

            var summary = new
            {
                Mode = modeCfg.ModeLabel,
                RuleModeId = modeCfg.RuleModeId,
                Expansions = modeCfg.Expansions,
                Policy = policyId,
                Players = players,
                Games = list.Count,
                Parallelism = parallel,
                ExecutionModel = (parallel > 1 && list.Count > 1 && !inProcess) ? "multi_process" : "in_process",
                Succeeded = ok.Count,
                Failed = list.Count - ok.Count,
                CompletionRate = list.Count == 0 ? 0.0 : Math.Round((double)ok.Count / list.Count, 4),
                TotalWallSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 3),
                ThroughputGamesPerSec = Math.Round(list.Count / Math.Max(0.001, totalSw.Elapsed.TotalSeconds), 3),
                SingleGameAvgMs = Math.Round(durations.DefaultIfEmpty(0).Average(), 1),
                SingleGameP50Ms = Math.Round(p50, 1),
                SingleGameP95Ms = Math.Round(p95, 1),
                AvgCommands = Math.Round(list.Select(r => (double)r.TotalCommands).DefaultIfEmpty(0).Average(), 1),
                AllSeatAvgScore = allScores.Count == 0 ? 0.0 : Math.Round(allScores.Average(), 2),
                AllSeatMedianScore = Math.Round(MedianInt(allScores), 2),
                AllSeatMinScore = allScores.Count == 0 ? 0 : allScores.First(),
                AllSeatMaxScore = allScores.Count == 0 ? 0 : allScores.Last(),
                WinnerAvgScore = winnerScores.Count == 0 ? 0.0 : Math.Round(winnerScores.Average(), 2),
                WinnerScores = winnerScores,
                LowestSeatAvgScore = lowestScores.Count == 0 ? 0.0 : Math.Round(lowestScores.Average(), 2),
                ScoreBreakdownAvg = new
                {
                    Base = AvgSeat(p => p.BaseScore),
                    Region = AvgSeat(p => p.RegionScore),
                    Resource = AvgSeat(p => p.ResourceScore),
                    Facility = AvgSeat(p => p.FacilityScore),
                    CityStyle = AvgSeat(p => p.CityStyleScore)
                },
                BoardAvg = new
                {
                    FacilitiesBuilt = AvgSeat(p => p.FacilitiesBuilt),
                    DeclaredStyles = AvgSeat(p => p.DeclaredStyles),
                    GoldVoucher = AvgSeat(p => p.GoldVoucher),
                    PureOriginium = AvgSeat(p => p.PureOriginium)
                },
                ValuationFullRatio = totalVals == 0 ? 0.0 : Math.Round(ok.Sum(m => (double)m.FullValuations) / totalVals, 4),
                FallbackRate = totalCmds == 0 ? 0.0 : Math.Round(ok.Sum(m => (double)m.FallbackCount) / totalCmds, 4),
                GamesDetail = list,
                Failures = list.Where(r => !r.Succeeded).Select(r => new { r.Seed, r.FailureReason }).ToList()
            };

            string json = JsonConvert.SerializeObject(summary, Formatting.Indented);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullOut = Path.GetFullPath(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                File.WriteAllText(fullOut, json);
            }
            Console.WriteLine(json);
            return ok.Count == list.Count ? 0 : 2;
        }

        private static int RunVerifyHeadless(Dictionary<string, string> opts)
        {
            int seed = GetInt(opts, "seed", 2026);
            int players = GetInt(opts, "players", 4);
            var modeCfg = ResolveModeConfig(opts, "entrepreneur");
            bool verbose = GetBool(opts, "verbose");
            string contentRoot = ResolveContentRoot(opts);

            var fastSession = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PlayerCount = players,
                RuleModeId = modeCfg.RuleModeId,
                EnabledExpansionIds = new List<string>(modeCfg.Expansions),
                ExplicitSeed = seed,
                LaunchPlayerOrder = null,
                GameId = "verify-headless-equivalence-" + seed,
                FastMode = true,
                FullValidationMode = false
            });

            var recorder = new MatchCommandReplayRecorder();
            recorder.Reset(fastSession.Session.State.GameId);
            int diagSteps = 0;
            var stepSw = Stopwatch.StartNew();
            fastSession.Session.CommandCommitted += (cmd, round, rev) =>
            {
                recorder.Record(cmd, "bot", round, rev);
                diagSteps++;
                if (verbose && (diagSteps % 50 == 0 || diagSteps <= 10))
                {
                    Console.Error.WriteLine($"  [Step {diagSteps}] t={stepSw.Elapsed.TotalSeconds:F2}s R{round} {fastSession.Session.State.Phase} P{cmd.PlayerId} {cmd.Kind} rev={rev}");
                }
            };

            var coordinator = new BotSeatCoordinator(fastSession.MapQuery, fastSession.ActiveCatalog.ContentDefinitions, fastSession.ActiveCatalog.TextCatalog, fastSession.EffectRegistry);
            var policy = new RandomBaselinePolicy();
            for (int p = 1; p <= players; p++)
            {
                coordinator.RegisterBotSeat(p, policy, seed * 31 + p, fastSession.Session.State.GameId);
            }

            var fastReport = coordinator.RunHeadlessEpisode(fastSession.Session, seed, maxCommands: 3000);
            if (!fastReport.Succeeded)
            {
                Console.Error.WriteLine("FastMode failed: " + fastReport.FailureReason);
                return 2;
            }

            var fullSession = HeadlessMatchSessionFactory.CreateWithPack(
                ExternalContentPack.Load(contentRoot),
                fastSession.Session.State.RuleConfiguration,
                seed,
                fastSession.Session.State.LaunchPlayerOrder,
                fastSession.Session.State.GameId,
                fastMode: false,
                fullValidationMode: true,
                explicitRandomState: GameplayRandomRuntime.Create(fastSession.Session.State.GameId));

            string replayJson = recorder.Serialize();
            var replayedResults = MatchCommandReplayRecorder.ReplayIntoSession(fullSession.Session, replayJson);

            var fastState = fastSession.Session.State;
            var fullState = fullSession.Session.State;

            bool scoresEqual = fastState.Players.Count == fullState.Players.Count &&
                fastState.Players.All(fp =>
                {
                    var sp = fullState.FindPlayer(fp.PlayerId);
                    return sp != null && sp.Score == fp.Score &&
                           sp.Resources.Originium == fp.Resources.Originium &&
                           sp.Resources.OriginiumShard == fp.Resources.OriginiumShard &&
                           sp.Resources.Iron == fp.Resources.Iron &&
                           sp.Resources.PureOriginium == fp.Resources.PureOriginium &&
                           sp.Resources.GoldVoucher == fp.Resources.GoldVoucher;
                });

            bool revisionEqual = fastState.EffectRuntime.StateRevision == fullState.EffectRuntime.StateRevision;
            bool phaseEqual = fastState.Round == fullState.Round && fastState.Phase == fullState.Phase;

            var output = new
            {
                Mode = modeCfg.ModeLabel,
                RuleModeId = modeCfg.RuleModeId,
                Expansions = modeCfg.Expansions,
                Seed = seed,
                CommandsReplayed = replayedResults.Count,
                ElapsedSeconds = Math.Round(stepSw.Elapsed.TotalSeconds, 2),
                ScoresEqual = scoresEqual,
                RevisionEqual = revisionEqual,
                PhaseEqual = phaseEqual,
                FastRevision = fastState.EffectRuntime.StateRevision,
                FullRevision = fullState.EffectRuntime.StateRevision,
                FastScores = fastState.Players.Select(p => new { p.PlayerId, p.Score }).ToList(),
                FullScores = fullState.Players.Select(p => new { p.PlayerId, p.Score }).ToList()
            };
            Console.WriteLine(JsonConvert.SerializeObject(output, Formatting.Indented));
            return scoresEqual && revisionEqual && phaseEqual ? 0 : 3;
        }

        private sealed class DuelJobSpec
        {
            public int Seed;
            public int CandidateSeat;
        }

        private static int RunDuel(Dictionary<string, string> opts)
        {
            string candidateId = GetStr(opts, "candidate", "hard");
            if (!TryResolveExplicitConfigPath(opts, "candidate-config", out string candidateConfig, out string candCfgErr))
            {
                Console.Error.WriteLine(candCfgErr);
                return 1;
            }
            string baselineId = GetStr(opts, "baseline", "random_baseline");
            string seedsRaw = GetStr(opts, "seeds", "101,102");
            int rotations = Math.Max(1, Math.Min(4, GetInt(opts, "rotations", 4)));
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            int players = GetInt(opts, "players", 4);
            var modeCfg = ResolveModeConfig(opts, "entrepreneur");
            bool inProcess = GetBool(opts, "in-process");
            string outPath = GetStr(opts, "out", null);
            string jobsFile = GetStr(opts, "worker-jobs-file", null);
            string contentRoot = ResolveContentRoot(opts);

            List<DuelJobSpec> jobs;
            List<int> seeds;
            if (!string.IsNullOrWhiteSpace(jobsFile) && File.Exists(jobsFile))
            {
                jobs = JsonConvert.DeserializeObject<List<DuelJobSpec>>(File.ReadAllText(jobsFile)) ?? new List<DuelJobSpec>();
                seeds = jobs.Select(j => j.Seed).Distinct().OrderBy(s => s).ToList();
            }
            else
            {
                seeds = seedsRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
                    .ToList();
                jobs = new List<DuelJobSpec>();
                foreach (int s in seeds)
                {
                    for (int r = 0; r < rotations; r++)
                    {
                        jobs.Add(new DuelJobSpec { Seed = s, CandidateSeat = (r % players) + 1 });
                    }
                }
            }

            var sw = Stopwatch.StartNew();
            List<DuelMatchOutcome> list;

            if (parallel > 1 && jobs.Count > 1 && !inProcess)
            {
                int workerCount = Math.Min(parallel, jobs.Count);
                var buckets = Enumerable.Range(0, workerCount).Select(_ => new List<DuelJobSpec>()).ToArray();
                for (int i = 0; i < jobs.Count; i++) buckets[i % workerCount].Add(jobs[i]);

                var commonArgs = new List<string>
                {
                    "--candidate", candidateId,
                    "--baseline", baselineId,
                    "--players", players.ToString(CultureInfo.InvariantCulture),
                    "--mode", modeCfg.ModeLabel,
                    "--expansions", string.Join(",", modeCfg.Expansions),
                    "--content", contentRoot
                };
                if (!string.IsNullOrWhiteSpace(candidateConfig))
                {
                    commonArgs.Add("--candidate-config");
                    commonArgs.Add(Path.GetFullPath(candidateConfig));
                }

                list = RunMultiProcessWorkers(
                    "duel",
                    commonArgs,
                    workerCount,
                    (w, tmpDir) =>
                    {
                        string sliceFile = Path.Combine(tmpDir, $"jobs_{w}.json");
                        File.WriteAllText(sliceFile, JsonConvert.SerializeObject(buckets[w]));
                        return new List<string> { "--worker-jobs-file", sliceFile };
                    },
                    path => JObject.Parse(File.ReadAllText(path))["Matches"]?.ToObject<List<DuelMatchOutcome>>() ?? new List<DuelMatchOutcome>());
            }
            else
            {
                var threadPack = new ThreadLocal<ExternalContentPack>(() => ExternalContentPack.Load(contentRoot));
                var matches = new ConcurrentBag<DuelMatchOutcome>();

                Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = parallel }, job =>
                {
                    var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                    {
                        ContentRoot = contentRoot,
                        PreloadedPack = threadPack.Value,
                        PlayerCount = players,
                        RuleModeId = modeCfg.RuleModeId,
                        EnabledExpansionIds = new List<string>(modeCfg.Expansions),
                        ExplicitSeed = job.Seed,
                        GameId = $"crn-{modeCfg.ModeLabel}-{players}-{job.Seed}",
                        FastMode = true,
                        FullValidationMode = false
                    });

                    var coordinator = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
                    var candPolicy = CreatePolicy(candidateId, headless.MapQuery, candidateConfig);
                    var basePolicy = CreatePolicy(baselineId, headless.MapQuery);

                    for (int p = 1; p <= players; p++)
                    {
                        bool isCand = p == job.CandidateSeat;
                        coordinator.RegisterBotSeat(p, isCand ? candPolicy : basePolicy, job.Seed * 97 + p * 13, headless.Session.State.GameId);
                    }

                    var report = coordinator.RunHeadlessEpisode(headless.Session, job.Seed, maxCommands: 3000);
                    var outcome = new DuelMatchOutcome
                    {
                        Seed = job.Seed,
                        CandidateSeat = job.CandidateSeat,
                        Succeeded = report.Succeeded,
                        FailureReason = report.FailureReason,
                        TotalCommands = report.Episode.TotalCommands,
                        ElapsedSeconds = Math.Round(report.Episode.ElapsedSeconds, 3),
                        FullValuations = report.Episode.FullValuationCount,
                        PartialValuations = report.Episode.PartialValuationCount,
                        UncoveredValuations = report.Episode.UncoveredValuationCount,
                        FallbackCount = report.Episode.FallbackCount
                    };

                    if (report.Succeeded && report.Episode.FinalScores.TryGetValue(job.CandidateSeat, out int candScore))
                    {
                        var oppScores = report.Episode.FinalScores.Where(kv => kv.Key != job.CandidateSeat).Select(kv => kv.Value).ToList();
                        outcome.CandidateScore = candScore;
                        outcome.BaselineAvgScore = oppScores.Count > 0 ? oppScores.Average() : 0.0;
                        outcome.ScoreMargin = candScore - outcome.BaselineAvgScore;

                        // 四人名次分：第一 3，第二 2，第三 1，第四 0（并列取均分）
                        var ordered = report.Episode.FinalScores.Values.OrderByDescending(v => v).ToList();
                        int higher = ordered.Count(v => v > candScore);
                        int tied = ordered.Count(v => v == candScore);
                        double rankSum = 0.0;
                        for (int k = 0; k < tied; k++) rankSum += Math.Max(0, (players - 1) - (higher + k));
                        outcome.RankScore = rankSum / Math.Max(1, tied);
                        outcome.IsWinner = report.Episode.WinnerPlayerIds.Contains(job.CandidateSeat);
                        outcome.WinShare = outcome.IsWinner ? 1.0 / Math.Max(1, report.Episode.WinnerPlayerIds.Count) : 0.0;
                    }

                    matches.Add(outcome);
                });

                list = matches.ToList();
            }

            sw.Stop();
            list = list.OrderBy(m => m.Seed).ThenBy(m => m.CandidateSeat).ToList();
            var ok = list.Where(m => m.Succeeded).ToList();

            double Mean(IEnumerable<double> vals) { var arr = vals.ToList(); return arr.Count == 0 ? 0.0 : arr.Average(); }
            double Ci95(IEnumerable<double> vals)
            {
                var arr = vals.ToList();
                if (arr.Count <= 1) return 0.0;
                double mean = arr.Average();
                double var = arr.Sum(x => (x - mean) * (x - mean)) / (arr.Count - 1);
                return 1.96 * Math.Sqrt(var / arr.Count);
            }

            var reportObj = new
            {
                Candidate = candidateId,
                Baseline = baselineId,
                Mode = modeCfg.ModeLabel,
                RuleModeId = modeCfg.RuleModeId,
                Expansions = modeCfg.Expansions,
                Players = players,
                Seeds = seeds,
                RotationsPerSeed = rotations,
                Parallelism = parallel,
                ExecutionModel = (parallel > 1 && jobs.Count > 1 && !inProcess) ? "multi_process" : "in_process",
                TotalMatches = list.Count,
                SucceededMatches = ok.Count,
                CompletionRate = list.Count == 0 ? 0.0 : Math.Round((double)ok.Count / list.Count, 4),
                CandidateWinRate = Math.Round(Mean(ok.Select(m => m.WinShare)), 4),
                CandidateAvgRankScore = Math.Round(Mean(ok.Select(m => m.RankScore)), 4),
                CandidateRankScoreCi95 = Math.Round(Ci95(ok.Select(m => m.RankScore)), 4),
                CandidateAvgScore = Math.Round(Mean(ok.Select(m => (double)m.CandidateScore)), 2),
                BaselineAvgScore = Math.Round(Mean(ok.Select(m => m.BaselineAvgScore)), 2),
                CandidateAvgScoreMargin = Math.Round(Mean(ok.Select(m => m.ScoreMargin)), 2),
                ScoreMarginCi95 = Math.Round(Ci95(ok.Select(m => m.ScoreMargin)), 2),
                AvgCommands = Math.Round(Mean(ok.Select(m => (double)m.TotalCommands)), 1),
                AvgGameSeconds = Math.Round(Mean(ok.Select(m => m.ElapsedSeconds)), 2),
                TotalWallSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                ValuationFullRatio = ok.Sum(m => m.FullValuations + m.PartialValuations + m.UncoveredValuations) == 0 ? 0.0 :
                    Math.Round(ok.Sum(m => (double)m.FullValuations) / ok.Sum(m => m.FullValuations + m.PartialValuations + m.UncoveredValuations), 4),
                FallbackRate = ok.Sum(m => m.TotalCommands) == 0 ? 0.0 :
                    Math.Round(ok.Sum(m => (double)m.FallbackCount) / ok.Sum(m => m.TotalCommands), 4),
                Matches = list
            };

            string json = JsonConvert.SerializeObject(reportObj, Formatting.Indented);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullOut = Path.GetFullPath(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                File.WriteAllText(fullOut, json);
            }
            Console.WriteLine(json);
            return ok.Count == list.Count ? 0 : 2;
        }

        private static int RunGauntlet(Dictionary<string, string> opts)
        {
            string candidateId = GetStr(opts, "candidate", "hard");
            if (!TryResolveExplicitConfigPath(opts, "candidate-config", out _, out string gauntletCfgErr))
            {
                Console.Error.WriteLine(gauntletCfgErr);
                return 1;
            }
            string seedsRaw = GetStr(opts, "seeds", "201,202");
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            string outPath = GetStr(opts, "out", null);
            var modeCfg = ResolveModeConfig(opts, "entrepreneur");
            var pool = new[] { "random_baseline", "fixed_ref_price", "easy", "normal" };
            var results = new List<JObject>();

            foreach (string opp in pool)
            {
                var subOpts = new Dictionary<string, string>(opts, StringComparer.OrdinalIgnoreCase)
                {
                    ["candidate"] = candidateId,
                    ["baseline"] = opp,
                    ["seeds"] = seedsRaw,
                    ["rotations"] = GetInt(opts, "rotations", 2).ToString(CultureInfo.InvariantCulture),
                    ["parallel"] = parallel.ToString(CultureInfo.InvariantCulture),
                    ["out"] = string.Empty
                };
                var originalOut = Console.Out;
                using var sw = new StringWriter();
                Console.SetOut(sw);
                try { RunDuel(subOpts); }
                finally { Console.SetOut(originalOut); }
                results.Add(JObject.Parse(sw.ToString()));
            }

            var report = new
            {
                Candidate = candidateId,
                Mode = modeCfg.ModeLabel,
                RuleModeId = modeCfg.RuleModeId,
                Expansions = modeCfg.Expansions,
                Pool = pool,
                AvgWinRate = Math.Round(results.Average(r => r["CandidateWinRate"].Value<double>()), 4),
                AvgRankScore = Math.Round(results.Average(r => r["CandidateAvgRankScore"].Value<double>()), 4),
                AvgScoreMargin = Math.Round(results.Average(r => r["CandidateAvgScoreMargin"].Value<double>()), 2),
                Opponents = results
            };
            string json = JsonConvert.SerializeObject(report, Formatting.Indented);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                string fullOut = Path.GetFullPath(outPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                File.WriteAllText(fullOut, json);
            }
            Console.WriteLine(json);
            return 0;
        }

        private static int RunQuiz(Dictionary<string, string> opts)
        {
            string file = GetStr(opts, "file", Path.Combine("tools", "ai", "benchmarks", "key_positions.json"));
            string policyId = GetStr(opts, "policy", "hard");
            if (!File.Exists(file))
            {
                Console.Error.WriteLine("Quiz file not found: " + file);
                return 1;
            }
            if (!TryResolveExplicitConfigPath(opts, "policy-config", out string policyConfig, out string quizCfgErr))
            {
                Console.Error.WriteLine(quizCfgErr);
                return 1;
            }

            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            TacticalDecisionService tactical;
            bool configLoaded = false;
            string configSha256 = null;
            string bundleVersion = null;
            if (!string.IsNullOrWhiteSpace(policyConfig))
            {
                if (!File.Exists(policyConfig))
                {
                    Console.Error.WriteLine("Policy config file not found: " + policyConfig);
                    return 1;
                }
                try
                {
                    byte[] rawBytes = File.ReadAllBytes(policyConfig);
                    configSha256 = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
                    string rawText = (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
                        ? System.Text.Encoding.UTF8.GetString(rawBytes, 3, rawBytes.Length - 3)
                        : System.Text.Encoding.UTF8.GetString(rawBytes);
                    var bundle = BotConfigResolver.LoadBundleFromJson(rawText);
                    if (bundle == null || bundle.ValueProfile == null)
                    {
                        Console.Error.WriteLine("Invalid policy config bundle: " + policyConfig);
                        return 1;
                    }
                    bundleVersion = bundle.BundleVersion;
                    configLoaded = true;
                    tactical = new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, bundle.DifficultyId ?? "tuned");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Failed to load policy config '" + policyConfig + "': " + ex.Message);
                    return 1;
                }
            }
            else
            {
                tactical = CreatePolicy(policyId, mapQuery, null) as TacticalDecisionService
                    ?? new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateDefault());
            }

            var doc = JObject.Parse(File.ReadAllText(file));
            var positions = (JArray)doc["Positions"];
            int passed = 0;
            var details = new List<object>();

            foreach (JObject pos in positions)
            {
                string id = pos["Id"].Value<string>();
                int round = pos["Round"]?.Value<int>() ?? 3;
                bool endgame = pos["Endgame"]?.Value<bool>() ?? (round >= 7);

                var res = new ResourceSet();
                if (pos["SelfResources"] is JObject sr)
                {
                    foreach (var p in sr.Properties())
                    {
                        if (Enum.TryParse<ResourceType>(p.Name, true, out var rt))
                            res.Set(rt, p.Value.Value<int>());
                    }
                }

                var view = new GameStateView
                {
                    GameId = "quiz-" + id,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    Round = round,
                    Phase = GamePhase.ActionRound1,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, CityLocationId = "A-01", Resources = res, InfluenceSupply = 5 },
                        new PlayerStateView { PlayerId = 2 },
                        new PlayerStateView { PlayerId = 3 },
                        new PlayerStateView { PlayerId = 4 }
                    }
                };
                var obs = BotObservationBuilder.Build(view, 1);
                var ctx = new StrategicContext { SeatPlayerId = 1, EndgameModeActive = endgame };
                var ledger = new InteractionLedger { GameId = view.GameId, ObserverPlayerId = 1 };
                if (pos["Relations"] is JObject relObj)
                {
                    foreach (var p in relObj.Properties())
                        if (int.TryParse(p.Name, out int targetPid)) ledger.Relations[targetPid] = p.Value.Value<double>();
                }

                var cands = new List<BotCandidate>();
                foreach (JObject cObj in (JArray)pos["Candidates"])
                {
                    var delta = new AssetDelta();
                    if (cObj["SelfDelta"] is JObject sd)
                    {
                        delta.Originium = sd["Originium"]?.Value<int>() ?? 0;
                        delta.OriginiumShard = sd["OriginiumShard"]?.Value<int>() ?? 0;
                        delta.Iron = sd["Iron"]?.Value<int>() ?? 0;
                        delta.PureOriginium = sd["PureOriginium"]?.Value<int>() ?? 0;
                        delta.GoldVoucher = sd["GoldVoucher"]?.Value<int>() ?? 0;
                        delta.Score = sd["Score"]?.Value<int>() ?? 0;
                        delta.PlaceInfluenceCount = sd["PlaceInfluenceCount"]?.Value<int>() ?? 0;
                        delta.RemoveInfluenceCount = sd["RemoveInfluenceCount"]?.Value<int>() ?? 0;
                        delta.ReplaceInfluenceCount = sd["ReplaceInfluenceCount"]?.Value<int>() ?? 0;
                        delta.MoveInfluenceCount = sd["MoveInfluenceCount"]?.Value<int>() ?? 0;
                        delta.EnterpriseUpgradeCount = sd["EnterpriseUpgradeCount"]?.Value<int>() ?? 0;
                        delta.CoverCharacterCount = sd["CoverCharacterCount"]?.Value<int>() ?? 0;
                    }

                    var impacts = new List<DirectPlayerImpact>();
                    if (cObj["Impacts"] is JArray impArr)
                    {
                        foreach (JObject impObj in impArr)
                        {
                            var imp = new DirectPlayerImpact { TargetPlayerId = impObj["TargetPlayerId"].Value<int>() };
                            imp.TargetDelta.RemoveInfluenceCount = impObj["RemoveInfluenceCount"]?.Value<int>() ?? 0;
                            imp.TargetDelta.GoldVoucher = impObj["GoldVoucher"]?.Value<int>() ?? 0;
                            impacts.Add(imp);
                        }
                    }

                    cands.Add(new BotCandidate
                    {
                        CandidateId = cObj["Id"].Value<string>(),
                        Category = cObj["Category"]?.Value<string>() ?? "event",
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = cObj["Category"]?.Value<string>() ?? "event",
                            IsExchange = cObj["IsExchange"]?.Value<bool>() ?? false,
                            IsDeclineOrEnd = cObj["IsDeclineOrEnd"]?.Value<bool>() ?? false,
                            ConsumesMainAction = cObj["ConsumesMainAction"]?.Value<bool>() ?? false,
                            SelfDelta = delta,
                            DirectPlayerImpacts = impacts,
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }

                // 考题仅测通用数值、取整、关系与交换（不带地图盲目加噪）
                var quizTactical = new TacticalDecisionService(mapQuery, tactical.ValueProfile.Profile, new TacticalScoringOptions
                {
                    EnableConversionCurve = tactical.Options.EnableConversionCurve,
                    EnableLocalSpatialEval = false,
                    EnableOneStepStyleEval = false,
                    EnableConditionPairEval = false,
                    EnableEndgameRoundingEval = tactical.Options.EnableEndgameRoundingEval,
                    EnableStrategicBonus = tactical.Options.EnableStrategicBonus,
                    EnableRelationBonus = tactical.Options.EnableRelationBonus,
                    RelationLambda = tactical.Options.RelationLambda,
                    RelationHalfScale = tactical.Options.RelationHalfScale,
                    RelationClampLimit = tactical.Options.RelationClampLimit,
                    Temperature = 0.0
                }, policyId);

                var decision = quizTactical.SelectDecision(obs, cands, ctx, ledger, null, new Random(1));
                var acceptable = pos["AcceptableIds"].Values<string>().ToHashSet(StringComparer.Ordinal);
                var bad = pos["BadIds"].Values<string>().ToHashSet(StringComparer.Ordinal);
                bool ok = decision != null && acceptable.Contains(decision.SelectedCandidateId) && !bad.Contains(decision.SelectedCandidateId);
                if (ok) passed++;
                details.Add(new
                {
                    Id = id,
                    Title = pos["Title"]?.Value<string>(),
                    Passed = ok,
                    Selected = decision?.SelectedCandidateId,
                    Score = Math.Round(decision?.Breakdown?.FinalScore ?? 0, 2)
                });
            }

            var summary = new
            {
                Policy = policyId,
                ConfigLoaded = configLoaded,
                ConfigSha256 = configSha256,
                BundleVersion = bundleVersion,
                Total = positions.Count,
                Passed = passed,
                PassRate = Math.Round((double)passed / Math.Max(1, positions.Count), 4),
                FailedItems = details.Where(d => !(bool)d.GetType().GetProperty("Passed").GetValue(d)).ToList()
            };
            Console.WriteLine(JsonConvert.SerializeObject(summary, Formatting.Indented));
            return passed == positions.Count ? 0 : 2;
        }

        private sealed class AbilityAuditStats
        {
            public string EntryKind = string.Empty;
            public string ActionId = string.Empty;
            public string DefinitionId = string.Empty;
            public string AbilityId = string.Empty;
            public string Description = string.Empty;
            public int EnabledCount;
            public int DisabledCount;
            public int EnumeratedCount;
            public int SelectedCount;
            public int CommittedCount;
            public double ScoreSum;
            public double ScoreMin = double.PositiveInfinity;
            public double ScoreMax = double.NegativeInfinity;
            public double GapToWinnerSum;
            public string SampleSourceCategory = string.Empty;
            public string SampleCoverage = string.Empty;
            public Dictionary<string, int> DisabledReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private static int RunAuditActions(Dictionary<string, string> opts)
        {
            var modeCfg = ResolveModeConfig(opts, "enterprise");
            string policyId = GetStr(opts, "policy", "hard_mix");
            if (!TryResolveExplicitConfigPath(opts, "policy-config", out string policyConfig, out string auditActCfgErr))
            {
                Console.Error.WriteLine(auditActCfgErr);
                return 1;
            }
            int players = GetInt(opts, "players", 4);
            int seed = GetInt(opts, "seed", 0);
            if (seed <= 0) seed = RandomNumberGenerator.GetInt32(100000, 99999999);
            string contentRoot = ResolveContentRoot(opts);

            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = players,
                RuleModeId = modeCfg.RuleModeId,
                EnabledExpansionIds = new List<string>(modeCfg.Expansions),
                ExplicitSeed = seed,
                GameId = $"audit-{modeCfg.ModeLabel}-{seed}",
                FastMode = false,
                FullValidationMode = false
            });

            var coordinator = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            bool useMixedRoutes = string.IsNullOrWhiteSpace(policyConfig) &&
                                  string.Equals(policyId, "hard_mix", StringComparison.OrdinalIgnoreCase);
            var assignedRoutes = useMixedRoutes ? BotDifficultyCatalog.AssignRoutesForBots(players, seed) : null;
            var sharedPolicy = useMixedRoutes ? null : CreatePolicy(policyId, headless.MapQuery, policyConfig);
            var seatPolicies = new Dictionary<int, IBotPolicy>();
            for (int p = 1; p <= players; p++)
            {
                var sp = useMixedRoutes
                    ? BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, assignedRoutes[p - 1], headless.MapQuery)
                    : sharedPolicy;
                seatPolicies[p] = sp;
                coordinator.RegisterBotSeat(p, sp, seed * 31 + p, headless.Session.State.GameId);
            }

            var adapter = new YC.AI.Adapters.BotCandidateAdapter(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var statsByKey = new Dictionary<string, AbilityAuditStats>(StringComparer.Ordinal);
            var cmdCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var optionIdToKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var rejectionStats = new Dictionary<string, (int Count, string SampleCand, string SamplePhase)>(StringComparer.Ordinal);
            var settlementOptStats = new Dictionary<string, (int Seen, int Selected, double ScoreSum, string Cov, string Desc)>(StringComparer.Ordinal);
            var openReqStats = new Dictionary<string, (int Total, int Declined, int Accepted, double ScoreSum)>(StringComparer.Ordinal);
            var enterpriseSpecialChosenLevels = new Dictionary<int, int>();
            var enterpriseSpecialMaxAvailLevels = new Dictionary<int, int>();
            var enterpriseSpecialChosenById = new Dictionary<string, int>(StringComparer.Ordinal);
            int enterpriseSpecialPickedMaxCount = 0;
            int enterpriseSpecialPickedLowerThanMaxCount = 0;
            var enterpriseSpecialLowerSamples = new List<string>();
            var charCoverByCard = new Dictionary<string, int>(StringComparer.Ordinal);
            var charUseModeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var charUseModeByCard = new Dictionary<string, int>(StringComparer.Ordinal);
            var declineBySource = new Dictionary<string, (int Accepted, int Declined)>(StringComparer.Ordinal);
            int endedSettlementWithOptions = 0;
            bool hasAbilityCatalogSeen = false;
            int actionRoundTurnsAudited = 0;

            AbilityAuditStats GetStat(YC.Domain.Effects.AbilityActionOption a)
            {
                string defId = a.SourceRef?.DefinitionId ?? string.Empty;
                string abId = a.SourceRef?.AbilityId ?? string.Empty;
                string key = $"{a.EntryKind}|{a.ActionId}|{defId}|{abId}";
                if (!statsByKey.TryGetValue(key, out var st))
                {
                    st = new AbilityAuditStats
                    {
                        EntryKind = a.EntryKind ?? string.Empty,
                        ActionId = a.ActionId ?? string.Empty,
                        DefinitionId = defId,
                        AbilityId = abId,
                        Description = (string.IsNullOrEmpty(a.EntryCostDescription) ? "" : "[COST:" + a.EntryCostDescription + "] ") + (a.Description ?? string.Empty)
                    };
                    statsByKey[key] = st;
                }
                if (!string.IsNullOrEmpty(a.OptionId)) optionIdToKey[a.OptionId] = key;
                return st;
            }

            headless.Session.CommandCommitted += (cmd, _, __) =>
            {
                string k = cmd.Kind.ToString();
                cmdCounts.TryGetValue(k, out int c);
                cmdCounts[k] = c + 1;
                if (cmd.Kind == GameCommandKind.InvokeSettlementOption && cmd.Parameters != null)
                {
                    if (cmd.Parameters.TryGetValue("optionId", out string optId) &&
                        !string.IsNullOrEmpty(optId) &&
                        optionIdToKey.TryGetValue(optId, out string aKey) &&
                        statsByKey.TryGetValue(aKey, out var st))
                    {
                        st.CommittedCount++;
                    }
                }
            };

            var rep = coordinator.RunHeadlessEpisode(
                headless.Session,
                seed,
                maxCommands: 3000,
                recordDecisions: true,
                beforeDecision: (runtime, obs) =>
                {
                    if (obs?.View == null) return;
                    var tac = runtime.Policy as TacticalDecisionService;

                    // 审计收尾/结算窗口候选项评分
                    if (obs.OpenRequests.Count == 0 && !string.IsNullOrEmpty(obs.View.ActiveSettlementWindowId) && tac != null)
                    {
                        var scands = adapter.EnumerateCandidates(obs, runtime.OperationIntent, allowOptionalInsertions: true, valueProfileService: tac.ValueProfile);
                        foreach (var sc in scands.Where(c => c.Category == "settlement.option"))
                        {
                            var brk = tac.ScoreCandidate(obs, sc, runtime.StrategicContext, runtime.Ledger, runtime.OperationIntent);
                            string skey = $"{sc.SourceId}|{sc.EffectSummary?.SourceCategory}|{string.Join(",", sc.EffectSummary?.CoverageGaps ?? new List<string>())}";
                            settlementOptStats.TryGetValue(skey, out var cur);
                            settlementOptStats[skey] = (cur.Seen + 1, cur.Selected, cur.ScoreSum + brk.FinalScore,
                                sc.EffectSummary?.CoverageLevel.ToString() ?? "", sc.CandidateId);
                        }
                        return;
                    }

                    if (obs.OpenRequests.Count > 0) return;
                    if (obs.Phase != GamePhase.ActionRound1 && obs.Phase != GamePhase.ActionRound2) return;
                    actionRoundTurnsAudited++;
                    if (obs.View.HasAbilityActionCatalog) hasAbilityCatalogSeen = true;

                    var allAbilities = obs.View.AbilityActions ?? new List<YC.Domain.Effects.AbilityActionOption>();
                    foreach (var a in allAbilities)
                    {
                        if (a == null) continue;
                        var st = GetStat(a);
                        if (a.Enabled) st.EnabledCount++;
                        else
                        {
                            st.DisabledCount++;
                            string dr = string.IsNullOrEmpty(a.DisabledReason) ? "disabled" : a.DisabledReason;
                            st.DisabledReasons.TryGetValue(dr, out int dc);
                            st.DisabledReasons[dr] = dc + 1;
                        }
                    }

                    if (tac == null) return;
                    var cands = adapter.EnumerateCandidates(obs, runtime.OperationIntent, allowOptionalInsertions: true, valueProfileService: tac.ValueProfile);
                    if (cands.Count == 0) return;

                    var scored = cands.Select(c => (Cand: c, Brk: tac.ScoreCandidate(obs, c, runtime.StrategicContext, runtime.Ledger, runtime.OperationIntent))).ToList();
                    double maxScore = scored.Max(x => x.Brk.FinalScore);

                    foreach (var item in scored)
                    {
                        if (item.Cand.Category != "ability_action") continue;
                        string optId = item.Cand.CandidateId.StartsWith("ability:", StringComparison.Ordinal)
                            ? item.Cand.CandidateId.Substring("ability:".Length)
                            : string.Empty;
                        if (!optionIdToKey.TryGetValue(optId, out string aKey) || !statsByKey.TryGetValue(aKey, out var st)) continue;
                        st.EnumeratedCount++;
                        double s = item.Brk.FinalScore;
                        st.ScoreSum += s;
                        if (s < st.ScoreMin) st.ScoreMin = s;
                        if (s > st.ScoreMax) st.ScoreMax = s;
                        st.GapToWinnerSum += (s - maxScore);
                        if (string.IsNullOrEmpty(st.SampleSourceCategory)) st.SampleSourceCategory = item.Cand.EffectSummary?.SourceCategory ?? string.Empty;
                        if (string.IsNullOrEmpty(st.SampleCoverage)) st.SampleCoverage = item.Cand.EffectSummary?.CoverageLevel.ToString() ?? string.Empty;
                    }
                },
                afterSubmission: (runtime, obs, selected, outcome) =>
                {
                    if (outcome != null && outcome.Submitted && !outcome.Accepted)
                    {
                        string rk = $"{selected?.CommandKind}|{selected?.Category}|{outcome.ErrorCode}|{outcome.Reason}";
                        rejectionStats.TryGetValue(rk, out var cur);
                        rejectionStats[rk] = (cur.Count + 1, selected?.CandidateId ?? "", $"R{obs?.Round}:{obs?.Phase}");
                    }
                    if (selected != null && obs != null)
                    {
                        if (selected.Category == "settlement.option")
                        {
                            string skey = $"{selected.SourceId}|{selected.EffectSummary?.SourceCategory}|{string.Join(",", selected.EffectSummary?.CoverageGaps ?? new List<string>())}";
                            settlementOptStats.TryGetValue(skey, out var cur);
                            settlementOptStats[skey] = (cur.Seen, cur.Selected + 1, cur.ScoreSum, cur.Cov ?? "", cur.Desc ?? selected.CandidateId);
                        }
                        else if (selected.CandidateId == "end_action:settlement_window" &&
                                 obs.SettlementOptions.Any(o => o.EntryKind != "optional_insertion"))
                        {
                            endedSettlementWithOptions++;
                        }
                        else if (obs.OpenRequests.Count > 0)
                        {
                            var req = obs.OpenRequests.FirstOrDefault(r => r.InteractionId == selected.RequestId) ?? obs.OpenRequests[0];
                            string ik = $"{req.Kind}|{req.PromptKey}";
                            bool isDecl = selected.EffectSummary?.IsDeclineOrEnd == true || selected.Category == "interaction.decline";
                            openReqStats.TryGetValue(ik, out var cur);
                            openReqStats[ik] = (cur.Total + 1, cur.Declined + (isDecl ? 1 : 0), cur.Accepted + (isDecl ? 0 : 1), cur.ScoreSum);

                            // 细粒度追踪：企业特效选择等级分布、角色牌盖放/使用模式、以及放弃来源分布
                            if (req.Kind == "enterprise.special" && !isDecl && selected.OptionIds != null && selected.OptionIds.Count > 0)
                            {
                                string chosenCid = selected.OptionIds[0];
                                var specArr = req.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "candidateSpecialIds")?.Value;
                                int ParseSpecLevel(string specId, string cid)
                                {
                                    string raw = !string.IsNullOrEmpty(specId) ? specId : (cid ?? string.Empty);
                                    var m = System.Text.RegularExpressions.Regex.Match(raw, @"(?:level|lv|l)[._-]?([1-5])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                    if (m.Success && int.TryParse(m.Groups[1].Value, out int lv)) return lv;
                                    var m2 = System.Text.RegularExpressions.Regex.Match(raw, @"\.([1-5])\.special", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                    if (m2.Success && int.TryParse(m2.Groups[1].Value, out int lv2)) return lv2;
                                    return 0;
                                }
                                int maxLv = 0;
                                int chosenLv = 0;
                                string chosenSpecId = chosenCid;
                                for (int i = 0; i < req.CandidateIds.Count; i++)
                                {
                                    string sid = (specArr?.Kind == YC.Domain.State.NormalizedValueKind.Array && i < specArr.Items.Count)
                                        ? (specArr.Items[i]?.StringValue ?? string.Empty)
                                        : string.Empty;
                                    int lv = ParseSpecLevel(sid, req.CandidateIds[i]);
                                    if (lv > maxLv) maxLv = lv;
                                    if (req.CandidateIds[i] == chosenCid)
                                    {
                                        chosenLv = lv;
                                        if (!string.IsNullOrEmpty(sid)) chosenSpecId = sid;
                                    }
                                }
                                enterpriseSpecialChosenLevels.TryGetValue(chosenLv, out int clc);
                                enterpriseSpecialChosenLevels[chosenLv] = clc + 1;
                                enterpriseSpecialMaxAvailLevels.TryGetValue(maxLv, out int mlc);
                                enterpriseSpecialMaxAvailLevels[maxLv] = mlc + 1;
                                enterpriseSpecialChosenById.TryGetValue(chosenSpecId, out int scnt);
                                enterpriseSpecialChosenById[chosenSpecId] = scnt + 1;
                                if (chosenLv >= maxLv) enterpriseSpecialPickedMaxCount++;
                                else
                                {
                                    enterpriseSpecialPickedLowerThanMaxCount++;
                                    if (enterpriseSpecialLowerSamples.Count < 15)
                                        enterpriseSpecialLowerSamples.Add($"R{obs.Round}:P{obs.SeatPlayerId}:picked={chosenSpecId}(L{chosenLv})<maxL{maxLv}");
                                }
                            }
                            else if (req.Kind == "character.cover.card" && selected.OptionIds != null && selected.OptionIds.Count > 0)
                            {
                                string itemId = selected.OptionIds[0];
                                var item = obs.View?.ItemZones?.Items?.FirstOrDefault(it => it.ItemId == itemId);
                                string cardKey = item?.DefinitionId ?? itemId;
                                charCoverByCard.TryGetValue(cardKey, out int cc);
                                charCoverByCard[cardKey] = cc + 1;
                            }
                            else if (req.Kind == "character.use.mode" && selected.OptionIds != null && selected.OptionIds.Count > 0)
                            {
                                string modeOpt = selected.OptionIds[0] ?? "unknown";
                                charUseModeCounts.TryGetValue(modeOpt, out int mc);
                                charUseModeCounts[modeOpt] = mc + 1;
                                var ownerNode = headless.Session.State.EffectRuntime.EffectNodes.FirstOrDefault(e => e.EffectId == req.OwnerEffectId);
                                string cardId = req.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "cardDefinitionId" || p.Name == "definitionId" || p.Name == "characterId")?.Value?.StringValue
                                    ?? ownerNode?.SourceId ?? "unknown";
                                string pairKey = $"{cardId}|{modeOpt}";
                                charUseModeByCard.TryGetValue(pairKey, out int pc);
                                charUseModeByCard[pairKey] = pc + 1;
                            }
                            else if (req.Kind == "action.decline_effect" || req.Kind == "effect.condition.confirm")
                            {
                                var ownerNode = headless.Session.State.EffectRuntime.EffectNodes.FirstOrDefault(e => e.EffectId == req.OwnerEffectId);
                                string src = !string.IsNullOrEmpty(ownerNode?.SourceId) ? ownerNode.SourceId : (ownerNode?.EffectTypeId ?? req.PromptKey ?? "unknown");
                                declineBySource.TryGetValue(src, out var ds);
                                declineBySource[src] = (ds.Accepted + (isDecl ? 0 : 1), ds.Declined + (isDecl ? 1 : 0));
                            }
                        }
                    }
                });

            foreach (var dec in rep.Episode.Decisions)
            {
                if (dec?.SelectedCandidateId != null && dec.SelectedCandidateId.StartsWith("ability:", StringComparison.Ordinal))
                {
                    string optId = dec.SelectedCandidateId.Substring("ability:".Length);
                    if (optionIdToKey.TryGetValue(optId, out string aKey) && statsByKey.TryGetValue(aKey, out var st))
                    {
                        st.SelectedCount++;
                    }
                }
            }

            var stFinal = headless.Session.State;

            // 终局企业等级分布 + EffectNodes 实际执行企业特效统计
            var enterpriseFinalLevelDist = new Dictionary<int, int>();
            var enterpriseFinalPerPlayer = new List<object>();
            var entDefs = headless.EffectRegistry?.EnterpriseDefinitions;
            if (entDefs != null)
            {
                var entQuery = new YC.Domain.Enterprises.EnterpriseStateQuery(entDefs);
                var activeEntIds = entQuery.GetEnterpriseItemIds(stFinal);
                if (activeEntIds != null)
                {
                    foreach (var pl in stFinal.Players)
                    {
                        var levels = new Dictionary<string, int>(StringComparer.Ordinal);
                        foreach (string eid in activeEntIds)
                        {
                            int lv = entQuery.GetLevel(stFinal, pl.PlayerId, eid);
                            if (lv < 0) continue;
                            enterpriseFinalLevelDist.TryGetValue(lv, out int cnt);
                            enterpriseFinalLevelDist[lv] = cnt + 1;
                            var eItem = stFinal.ItemZones.Items.FirstOrDefault(it => it.ItemId == eid);
                            levels[eItem?.DefinitionId ?? eid] = lv;
                        }
                        enterpriseFinalPerPlayer.Add(new { pl.PlayerId, Levels = levels });
                    }
                }
            }

            var entSpecialNodeStatus = stFinal.EffectRuntime.EffectNodes
                .Where(n => n.EffectTypeId == YC.Domain.Effects.LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                            n.EffectTypeId == YC.Domain.Enterprises.EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId ||
                            n.EffectTypeId == YC.Domain.Enterprises.EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
                .GroupBy(n => $"{n.EffectTypeId}|{n.Status}|{n.FailureReason ?? ""}", StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var entFinalProj = YC.Domain.Rules.EntrepreneurContent.Project(stFinal, GameStateViewer.Spectator);
            var entByPlayer = (entFinalProj?.Players ?? new List<YC.Domain.Rules.EntrepreneurPlayerView>())
                .ToDictionary(p => p.PlayerId, p => p.DefinitionId ?? string.Empty);

            var seatSummary = stFinal.Players.Select(pl =>
            {
                var fs = stFinal.FinalScoring?.PlayerScores?.FirstOrDefault(x => x.PlayerId == pl.PlayerId);
                var rt = coordinator.Seats[pl.PlayerId];
                entByPlayer.TryGetValue(pl.PlayerId, out string entrepreneurId);
                return new
                {
                    pl.PlayerId,
                    EntrepreneurId = entrepreneurId ?? string.Empty,
                    TotalScore = fs != null ? fs.TotalScore : pl.Score,
                    BaseScore = fs?.BaseScore ?? 0,
                    RegionScore = fs?.RegionScore ?? 0,
                    ResourceScore = fs?.ResourceScore ?? 0,
                    Originium = pl.Resources?.Originium ?? 0,
                    OriginiumShard = pl.Resources?.OriginiumShard ?? 0,
                    Iron = pl.Resources?.Iron ?? 0,
                    PureOriginium = pl.Resources?.PureOriginium ?? 0,
                    GoldVoucher = pl.Resources?.GoldVoucher ?? 0,
                    NonPureResourceScore = (fs?.ResourceScore ?? 0) - (pl.Resources?.PureOriginium ?? 0),
                    FacilityScore = fs?.FacilityScore ?? 0,
                    CityStyleScore = fs?.CityStyleScore ?? 0,
                    Facilities = stFinal.Map.Facilities.Count(f => f.PlayerId == pl.PlayerId),
                    DeclaredStyles = pl.DeclaredCityStyles.Select(s => s.CityStyleId).ToList(),
                    RouteStance = rt.StrategicContext?.RouteStance.ToString() ?? "Undecided",
                    RouteReason = rt.StrategicContext?.RouteReason ?? string.Empty,
                    PrimaryEnterprise = rt.StrategicContext?.EnterpriseFocus?.PrimaryEnterpriseDefId ?? string.Empty,
                    OpeningAccelerator = rt.StrategicContext?.EnterpriseFocus?.OpeningAcceleratorDefId ?? string.Empty,
                    StrategySwitches = rt.StrategicContext?.InvalidationConditions ?? new List<string>(),
                    rt.SubmittedCommands,
                    rt.RejectedCommands,
                    rt.FallbackCount,
                    rt.LastDiagnostic
                };
            }).ToList();

            var abilityRows = statsByKey.Values
                .OrderByDescending(x => x.EntryKind == "special")
                .ThenByDescending(x => x.EnabledCount)
                .ThenBy(x => x.ActionId, StringComparer.Ordinal)
                .Select(x => new
                {
                    x.EntryKind,
                    x.ActionId,
                    x.DefinitionId,
                    x.AbilityId,
                    x.Description,
                    x.EnabledCount,
                    x.DisabledCount,
                    x.EnumeratedCount,
                    x.SelectedCount,
                    x.CommittedCount,
                    AvgScore = x.EnumeratedCount > 0 ? Math.Round(x.ScoreSum / x.EnumeratedCount, 2) : 0.0,
                    MinScore = x.EnumeratedCount > 0 ? Math.Round(x.ScoreMin, 2) : 0.0,
                    MaxScore = x.EnumeratedCount > 0 ? Math.Round(x.ScoreMax, 2) : 0.0,
                    AvgGapToWinner = x.EnumeratedCount > 0 ? Math.Round(x.GapToWinnerSum / x.EnumeratedCount, 2) : 0.0,
                    x.SampleSourceCategory,
                    x.SampleCoverage,
                    TopDisabledReasons = x.DisabledReasons.OrderByDescending(kv => kv.Value).Take(3).ToDictionary(kv => kv.Key, kv => kv.Value)
                }).ToList();

            var builtByDefId = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var bf in stFinal.Map.Facilities)
            {
                if (bf == null || string.IsNullOrEmpty(bf.FacilityCardId)) continue;
                string fDefId = bf.FacilityCardId;
                var fItem = stFinal.ItemZones?.Items?.FirstOrDefault(it => it != null && it.ItemId == bf.FacilityCardId);
                if (fItem != null && !string.IsNullOrEmpty(fItem.DefinitionId))
                    fDefId = fItem.DefinitionId;
                builtByDefId.TryGetValue(fDefId, out int bCnt);
                builtByDefId[fDefId] = bCnt + 1;
            }

            var remainingSupplyByDefId = new Dictionary<string, int>(StringComparer.Ordinal);
            int remainingDeckCount = 0;
            if (stFinal.ItemZones?.Zones != null && stFinal.ItemZones.Items != null)
            {
                var supplyZoneIds = new HashSet<string>(
                    stFinal.ItemZones.Zones
                        .Where(z => z != null &&
                                    (z.TemplateId == "core.zone.facility_supply" ||
                                     (z.LocalZoneId ?? string.Empty).StartsWith("facility_supply", StringComparison.Ordinal)))
                        .Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                var deckZoneIds = new HashSet<string>(
                    stFinal.ItemZones.Zones
                        .Where(z => z != null &&
                                    (z.TemplateId == "core.zone.facility_deck" ||
                                     string.Equals(z.LocalZoneId, "facility_deck", StringComparison.Ordinal)))
                        .Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                foreach (var it in stFinal.ItemZones.Items)
                {
                    if (it == null) continue;
                    if (supplyZoneIds.Contains(it.ZoneId))
                    {
                        string fDef = !string.IsNullOrEmpty(it.DefinitionId) ? it.DefinitionId : (it.ItemId ?? string.Empty);
                        if (!string.IsNullOrEmpty(fDef))
                        {
                            remainingSupplyByDefId.TryGetValue(fDef, out int sCnt);
                            remainingSupplyByDefId[fDef] = sCnt + 1;
                        }
                    }
                    else if (deckZoneIds.Contains(it.ZoneId))
                    {
                        remainingDeckCount++;
                    }
                }
            }
            else
            {
                foreach (string fid in stFinal.Decks.FacilitySupply)
                {
                    if (string.IsNullOrEmpty(fid)) continue;
                    string fDef = stFinal.ItemZones?.Items?.FirstOrDefault(it => it != null && it.ItemId == fid)?.DefinitionId ?? fid;
                    remainingSupplyByDefId.TryGetValue(fDef, out int sCnt);
                    remainingSupplyByDefId[fDef] = sCnt + 1;
                }
                remainingDeckCount = stFinal.Decks.FacilityDeck.Count;
            }

            var report = new
            {
                Mode = modeCfg.ModeLabel,
                Seed = seed,
                Succeeded = rep.Succeeded,
                FailureReason = rep.FailureReason,
                HasAbilityActionCatalog = hasAbilityCatalogSeen,
                ActionRoundTurnsAudited = actionRoundTurnsAudited,
                CommandCounts = cmdCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                Seats = seatSummary,
                Rejections = rejectionStats.OrderByDescending(kv => kv.Value.Count).Select(kv => new
                {
                    Key = kv.Key,
                    Count = kv.Value.Count,
                    SampleCandidate = kv.Value.SampleCand,
                    SampleWhen = kv.Value.SamplePhase
                }).ToList(),
                EndedSettlementWithOptionsCount = endedSettlementWithOptions,
                SettlementOptions = settlementOptStats.OrderByDescending(kv => kv.Value.Seen).Select(kv => new
                {
                    Key = kv.Key,
                    Seen = kv.Value.Seen,
                    Selected = kv.Value.Selected,
                    AvgScore = kv.Value.Seen > 0 ? Math.Round(kv.Value.ScoreSum / kv.Value.Seen, 2) : 0.0,
                    Coverage = kv.Value.Cov
                }).ToList(),
                OpenRequests = openReqStats.OrderByDescending(kv => kv.Value.Declined).ThenByDescending(kv => kv.Value.Total).Select(kv => new
                {
                    Key = kv.Key,
                    Total = kv.Value.Total,
                    Accepted = kv.Value.Accepted,
                    Declined = kv.Value.Declined
                }).ToList(),
                EnterpriseUtilization = new
                {
                    FinalLevelDist = enterpriseFinalLevelDist.OrderBy(kv => kv.Key).ToDictionary(kv => "L" + kv.Key, kv => kv.Value),
                    FinalLevelsByPlayer = enterpriseFinalPerPlayer,
                    SpecialChosenLevelDist = enterpriseSpecialChosenLevels.OrderBy(kv => kv.Key).ToDictionary(kv => "L" + kv.Key, kv => kv.Value),
                    SpecialMaxAvailLevelDist = enterpriseSpecialMaxAvailLevels.OrderBy(kv => kv.Key).ToDictionary(kv => "L" + kv.Key, kv => kv.Value),
                    SpecialPickedMaxCount = enterpriseSpecialPickedMaxCount,
                    SpecialPickedLowerThanMaxCount = enterpriseSpecialPickedLowerThanMaxCount,
                    SpecialLowerSamples = enterpriseSpecialLowerSamples,
                    SpecialChosenById = enterpriseSpecialChosenById.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    SpecialEffectNodeStatus = entSpecialNodeStatus
                },
                CharacterUtilization = new
                {
                    CoverByCard = charCoverByCard.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    UseModeCounts = charUseModeCounts.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    UseModeByCard = charUseModeByCard.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    DeclineEffectBySource = declineBySource.OrderByDescending(kv => kv.Value.Declined).ThenByDescending(kv => kv.Value.Accepted)
                        .ToDictionary(kv => kv.Key, kv => new { kv.Value.Accepted, kv.Value.Declined })
                },
                FacilityUtilization = new
                {
                    BuiltByDefId = builtByDefId.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    RemainingSupplyByDefId = remainingSupplyByDefId.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    RemainingDeckCount = remainingDeckCount
                },
                AbilityActions = abilityRows
            };

            Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
            return rep.Succeeded ? 0 : 2;
        }

        private static int RunReplay(Dictionary<string, string> opts)
        {
            string savePath = GetStr(opts, "save", "");
            if (string.IsNullOrWhiteSpace(savePath) || !File.Exists(savePath))
            {
                Console.Error.WriteLine("Save file not found: " + savePath);
                return 1;
            }
            string contentRoot = ResolveContentRoot(opts);
            var raw = JsonConvert.DeserializeObject<Dictionary<string, object>>(File.ReadAllText(savePath));
            var payload = raw != null && raw.TryGetValue("Payload", out var p) ? p?.ToString() : File.ReadAllText(savePath);
            var saveData = JsonConvert.DeserializeObject<MatchSaveData>(payload);
            var verify = MatchReplayVerifier.Verify(saveData, contentRoot);
            Console.WriteLine(JsonConvert.SerializeObject(verify, Formatting.Indented));
            return verify.Succeeded ? 0 : 4;
        }

        private sealed class SeatScoreBreakdown
        {
            public int PlayerId;
            public string EntrepreneurId = string.Empty;
            public List<string> Enterprises = new List<string>();
            public int TotalScore;
            public int BaseScore;
            public int RegionScore;
            public int ResourceScore;
            public int FacilityScore;
            public int CityStyleScore;
            public int GoldVoucher;
            public int PureOriginium;
            public int FacilitiesBuilt;
            public int DeclaredStyles;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<string> OverlayAccess;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<string> OfferedEnterprises;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<string> DeclaredCityStyleIds;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public SortedDictionary<string, int> CommandKindCounts;
        }

        private sealed class BenchmarkGameOutcome
        {
            public int Seed;
            public bool Succeeded;
            public string FailureReason;
            public int CompletedRounds;
            public int TotalCommands;
            public double ElapsedSeconds;
            public int FullValuations;
            public int PartialValuations;
            public int UncoveredValuations;
            public int FallbackCount;
            public List<int> WinnerPlayerIds = new List<int>();
            public List<string> PublicEnterprises = new List<string>();
            public List<SeatScoreBreakdown> Players = new List<SeatScoreBreakdown>();
        }

        private sealed class DuelMatchOutcome
        {
            public int Seed;
            public int CandidateSeat;
            public bool Succeeded;
            public string FailureReason;
            public int CandidateScore;
            public double BaselineAvgScore;
            public double ScoreMargin;
            public double RankScore;
            public bool IsWinner;
            public double WinShare;
            public int TotalCommands;
            public double ElapsedSeconds;
            public int FullValuations;
            public int PartialValuations;
            public int UncoveredValuations;
            public int FallbackCount;
        }
    }
}
