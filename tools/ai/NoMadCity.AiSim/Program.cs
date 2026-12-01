using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
                default:
                    Console.Error.WriteLine("Unknown command: " + cmd);
                    PrintUsage();
                    return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("NoMadCity.AiSim commands:");
            Console.WriteLine("  benchmark [--games 12] [--parallel 4] [--players 4] [--mode entrepreneur] [--policy random_baseline|hard] [--seed 1001]");
            Console.WriteLine("  verify-headless [--seed 2026] [--players 4] [--mode entrepreneur] [--verbose]");
            Console.WriteLine("  replay --save <path-to-save.json>");
            Console.WriteLine("  duel --candidate <policy-id> [--candidate-config <json>] [--baseline <policy-id>] [--seeds 101,102,103] [--rotations 4] [--parallel 4] [--out <json>]");
            Console.WriteLine("  gauntlet --candidate <policy-id> [--seeds 201,202] [--parallel 4] [--out <json>]");
            Console.WriteLine("  quiz [--file tools/ai/benchmarks/key_positions.json] [--policy hard]");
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

        private static int GetInt(Dictionary<string, string> opts, string key, int def)
            => opts.TryGetValue(key, out string v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : def;

        private static bool GetBool(Dictionary<string, string> opts, string key)
            => opts.TryGetValue(key, out string v) && (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1");

        private static string GetStr(Dictionary<string, string> opts, string key, string def)
            => opts.TryGetValue(key, out string v) && !string.IsNullOrWhiteSpace(v) ? v : def;

        private static List<string> ExpansionsForMode(string mode)
        {
            return mode == "core"
                ? new List<string> { "core" }
                : mode == "enterprise"
                    ? new List<string> { "core", "enterprise" }
                    : new List<string> { "core", "enterprise", "infected" };
        }

        private static IBotPolicy CreatePolicy(string policyId, IMapQueryService mapQuery, string configPath = null)
        {
            if (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
            {
                var root = JObject.Parse(File.ReadAllText(configPath));
                var profile = ValueProfileFactory.CreateDefault();
                var vpToken = root["ValueProfile"];
                if (vpToken != null)
                {
                    if (vpToken["ProfileVersion"] != null) profile.ProfileVersion = vpToken["ProfileVersion"].Value<string>();
                    if (vpToken["OpponentHarmWeight"] != null) profile.OpponentHarmWeight = vpToken["OpponentHarmWeight"].Value<double>();
                    if (vpToken["ActionOpportunityCostScale"] != null) profile.ActionOpportunityCostScale = vpToken["ActionOpportunityCostScale"].Value<double>();
                    if (vpToken["RoundConversionCurves"] is JObject curves)
                    {
                        foreach (var prop in curves.Properties())
                        {
                            if (Enum.TryParse<AssetValueKind>(prop.Name, true, out var kind) && prop.Value is JArray arr && arr.Count == 8)
                            {
                                profile.RoundConversionCurves[kind] = arr.Select(x => x.Value<double>()).ToArray();
                            }
                        }
                    }
                }
                var opts = root["ScoringOptions"] != null
                    ? root["ScoringOptions"].ToObject<TacticalScoringOptions>()
                    : new TacticalScoringOptions();
                return new TacticalDecisionService(mapQuery, profile, opts, root["DifficultyId"]?.Value<string>() ?? "tuned");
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
                        EnableEndgameRoundingEval = true,
                        EnableStrategicBonus = false,
                        EnableRelationBonus = false
                    }, "conversion_local");

                case "with_strategic":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Neutral, mapQuery);

                case "with_ledger":
                case "hard":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, mapQuery);

                case "hard_vindictive":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Vindictive, mapQuery);

                case "normal":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Normal, BotRelationStyleId.Balanced, mapQuery);

                case "easy":
                    return BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Easy, BotRelationStyleId.Balanced, mapQuery);

                default:
                    throw new ArgumentException("Unknown policy id: " + policyId);
            }
        }

        private static int RunBenchmark(Dictionary<string, string> opts)
        {
            int games = GetInt(opts, "games", 12);
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            int players = GetInt(opts, "players", 4);
            string mode = GetStr(opts, "mode", "entrepreneur");
            string policyId = GetStr(opts, "policy", "random_baseline");
            int baseSeed = GetInt(opts, "seed", 1001);
            string contentRoot = GetStr(opts, "content", HeadlessMatchSessionFactory.ResolveDefaultContentRoot());

            var totalSw = Stopwatch.StartNew();
            var threadPack = new ThreadLocal<ExternalContentPack>(() => ExternalContentPack.Load(contentRoot));
            var reports = new ConcurrentBag<BotRunReport>();

            Parallel.For(0, games, new ParallelOptions { MaxDegreeOfParallelism = parallel }, idx =>
            {
                int seed = baseSeed + idx;
                var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                {
                    ContentRoot = contentRoot,
                    PreloadedPack = threadPack.Value,
                    PlayerCount = players,
                    RuleModeId = mode,
                    EnabledExpansionIds = ExpansionsForMode(mode),
                    ExplicitSeed = seed,
                    GameId = $"bench-{mode}-{players}-{seed}",
                    FastMode = true,
                    FullValidationMode = false
                });

                var coordinator = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions);
                var policy = CreatePolicy(policyId, headless.MapQuery);
                bool verbose = GetBool(opts, "verbose");
                int maxCmds = GetInt(opts, "max-commands", 3000);
                var stepSw = Stopwatch.StartNew();
                int stepCounter = 0;
                if (verbose)
                {
                    headless.Session.CommandCommitted += (cmd, round, rev) =>
                    {
                        stepCounter++;
                        if (stepCounter <= 20 || stepCounter % 50 == 0)
                        {
                            Console.Error.WriteLine($"  [Seed {seed} Step {stepCounter}] t={stepSw.Elapsed.TotalSeconds:F2}s R{round} {headless.Session.State.Phase} P{cmd.PlayerId} {cmd.Kind} {string.Join(",", cmd.OptionIds.Take(2))} rev={rev}");
                        }
                    };
                }
                for (int p = 1; p <= players; p++)
                {
                    coordinator.RegisterBotSeat(p, policy, seed * 31 + p, headless.Session.State.GameId);
                }

                var rep = coordinator.RunHeadlessEpisode(headless.Session, seed, maxCommands: maxCmds);
                reports.Add(rep);
            });

            totalSw.Stop();
            var list = reports.OrderBy(r => r.Episode.Seed).ToList();
            var durations = list.Select(r => r.Episode.ElapsedSeconds * 1000.0).OrderBy(x => x).ToList();
            int passed = list.Count(r => r.Succeeded);
            double p50 = durations.Count > 0 ? durations[durations.Count / 2] : 0;
            double p95 = durations.Count > 0 ? durations[(int)Math.Min(durations.Count - 1, Math.Floor(durations.Count * 0.95))] : 0;

            var summary = new
            {
                Mode = mode,
                Policy = policyId,
                Players = players,
                Games = games,
                Parallelism = parallel,
                Succeeded = passed,
                Failed = games - passed,
                TotalWallSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 3),
                ThroughputGamesPerSec = Math.Round(games / Math.Max(0.001, totalSw.Elapsed.TotalSeconds), 3),
                SingleGameAvgMs = Math.Round(durations.DefaultIfEmpty(0).Average(), 1),
                SingleGameP50Ms = Math.Round(p50, 1),
                SingleGameP95Ms = Math.Round(p95, 1),
                AvgCommands = Math.Round(list.Select(r => (double)r.Episode.TotalCommands).DefaultIfEmpty(0).Average(), 1),
                Failures = list.Where(r => !r.Succeeded).Select(r => new { r.Episode.Seed, r.FailureReason }).ToList()
            };

            Console.WriteLine(JsonConvert.SerializeObject(summary, Formatting.Indented));
            return passed == games ? 0 : 2;
        }

        private static int RunVerifyHeadless(Dictionary<string, string> opts)
        {
            int seed = GetInt(opts, "seed", 2026);
            int players = GetInt(opts, "players", 4);
            string mode = GetStr(opts, "mode", "entrepreneur");
            bool verbose = GetBool(opts, "verbose");
            string contentRoot = GetStr(opts, "content", HeadlessMatchSessionFactory.ResolveDefaultContentRoot());

            var fastSession = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PlayerCount = players,
                RuleModeId = mode,
                EnabledExpansionIds = ExpansionsForMode(mode),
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

            var coordinator = new BotSeatCoordinator(fastSession.MapQuery, fastSession.ActiveCatalog.ContentDefinitions);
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
                Seed = seed,
                CommandsReplayed = replayedResults.Count,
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

        private static int RunDuel(Dictionary<string, string> opts)
        {
            string candidateId = GetStr(opts, "candidate", "hard");
            string candidateConfig = GetStr(opts, "candidate-config", null);
            string baselineId = GetStr(opts, "baseline", "random_baseline");
            string seedsRaw = GetStr(opts, "seeds", "101,102");
            int rotations = Math.Max(1, Math.Min(4, GetInt(opts, "rotations", 4)));
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            int players = GetInt(opts, "players", 4);
            string mode = GetStr(opts, "mode", "entrepreneur");
            string outPath = GetStr(opts, "out", null);
            string contentRoot = GetStr(opts, "content", HeadlessMatchSessionFactory.ResolveDefaultContentRoot());

            var seeds = seedsRaw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.Parse(s.Trim(), CultureInfo.InvariantCulture))
                .ToList();

            var jobs = new List<(int Seed, int CandidateSeat)>();
            foreach (int s in seeds)
            {
                for (int r = 0; r < rotations; r++)
                {
                    jobs.Add((s, (r % players) + 1));
                }
            }

            var sw = Stopwatch.StartNew();
            var threadPack = new ThreadLocal<ExternalContentPack>(() => ExternalContentPack.Load(contentRoot));
            var matches = new ConcurrentBag<DuelMatchOutcome>();

            Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = parallel }, job =>
            {
                var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                {
                    ContentRoot = contentRoot,
                    PreloadedPack = threadPack.Value,
                    PlayerCount = players,
                    RuleModeId = mode,
                    EnabledExpansionIds = ExpansionsForMode(mode),
                    ExplicitSeed = job.Seed,
                    GameId = $"crn-{mode}-{players}-{job.Seed}",
                    FastMode = true,
                    FullValidationMode = false
                });

                var coordinator = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions);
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
                    ElapsedSeconds = report.Episode.ElapsedSeconds,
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

            sw.Stop();
            var list = matches.OrderBy(m => m.Seed).ThenBy(m => m.CandidateSeat).ToList();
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
                Mode = mode,
                Players = players,
                Seeds = seeds,
                RotationsPerSeed = rotations,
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
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                File.WriteAllText(outPath, json);
            }
            Console.WriteLine(json);
            return ok.Count == list.Count ? 0 : 2;
        }

        private static int RunGauntlet(Dictionary<string, string> opts)
        {
            string candidateId = GetStr(opts, "candidate", "hard");
            string seedsRaw = GetStr(opts, "seeds", "201,202");
            int parallel = Math.Max(1, GetInt(opts, "parallel", 4));
            string outPath = GetStr(opts, "out", null);
            var pool = new[] { "random_baseline", "fixed_ref_price", "easy", "normal" };
            var results = new List<JObject>();

            foreach (string opp in pool)
            {
                var subOpts = new Dictionary<string, string>(opts, StringComparer.OrdinalIgnoreCase)
                {
                    ["candidate"] = candidateId,
                    ["baseline"] = opp,
                    ["seeds"] = seedsRaw,
                    ["rotations"] = "2",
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
                Pool = pool,
                AvgWinRate = Math.Round(results.Average(r => r["CandidateWinRate"].Value<double>()), 4),
                AvgRankScore = Math.Round(results.Average(r => r["CandidateAvgRankScore"].Value<double>()), 4),
                AvgScoreMargin = Math.Round(results.Average(r => r["CandidateAvgScoreMargin"].Value<double>()), 2),
                Opponents = results
            };
            string json = JsonConvert.SerializeObject(report, Formatting.Indented);
            if (!string.IsNullOrWhiteSpace(outPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
                File.WriteAllText(outPath, json);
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

            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var tactical = CreatePolicy(policyId, mapQuery) as TacticalDecisionService
                ?? new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateDefault());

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
                Total = positions.Count,
                Passed = passed,
                PassRate = Math.Round((double)passed / Math.Max(1, positions.Count), 4),
                FailedItems = details.Where(d => !(bool)d.GetType().GetProperty("Passed").GetValue(d)).ToList()
            };
            Console.WriteLine(JsonConvert.SerializeObject(summary, Formatting.Indented));
            return passed == positions.Count ? 0 : 2;
        }

        private static int RunReplay(Dictionary<string, string> opts)
        {
            string savePath = GetStr(opts, "save", "");
            if (string.IsNullOrWhiteSpace(savePath) || !File.Exists(savePath))
            {
                Console.Error.WriteLine("Save file not found: " + savePath);
                return 1;
            }
            var raw = JsonConvert.DeserializeObject<Dictionary<string, object>>(File.ReadAllText(savePath));
            var payload = raw != null && raw.TryGetValue("Payload", out var p) ? p?.ToString() : File.ReadAllText(savePath);
            var saveData = JsonConvert.DeserializeObject<MatchSaveData>(payload);
            var verify = MatchReplayVerifier.Verify(saveData);
            Console.WriteLine(JsonConvert.SerializeObject(verify, Formatting.Indented));
            return verify.Succeeded ? 0 : 4;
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
