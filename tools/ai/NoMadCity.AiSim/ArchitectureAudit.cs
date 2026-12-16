using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YC.AI.Contracts;
using YC.AI.Observation;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace NoMadCity.AiSim
{
    // 隔离估值探针。只构造玩家投影与候选摘要，不向会话提交命令。
    internal static class ArchitectureAudit
    {
        public static int Run(string config, bool assertMode = false)
        {
            if (config != null && !File.Exists(config)) throw new FileNotFoundException(config);
            var session = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                RuleModeId = "standard", EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                PlayerCount = 4, GameId = "isolated-valuation-probe", ExplicitSeed = 20261215
            });
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery, config);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 8;
            view.MaxRounds = 8;
            view.Phase = GamePhase.ResourceCollection;
            var self = view.Players.Single(p => p.PlayerId == 1);
            self.ActedMainActionThisTurn = true;
            self.RemainingMainActionsThisTurn = 0;
            self.MainActionBudgetBatches = null;
            self.Resources = new ResourceSet { Iron = 5, GoldVoucher = 2 };
            var obs = BotObservationBuilder.Build(view, 1);
            var ctx = new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true,
                DynamicBoardEngines = new DynamicBoardEnginePlan() };
            var vp = policy.ResolveProfileForObservation(obs, ctx);
            var impact = new BotCandidate();
            impact.DirectPlayerImpacts.Add(new DirectPlayerImpact { TargetPlayerId = 2, TargetDelta = new AssetDelta { Score = 1 } });
            var ledger = new InteractionLedger { ObserverPlayerId = 1, Relations = { [2] = 30 } };
            var relation = policy.ScoreCandidate(obs, impact, ctx, ledger, null).RelationBonus;
            var phases = new List<(string Phase, int RemainingMainActionsInRound, double SixthIron)>();
            foreach (var phase in new[] { GamePhase.RoundStart, GamePhase.CharacterCover, GamePhase.ResourceCollection, GamePhase.Cleanup })
            {
                view.Phase = phase;
                var pricing = policy.ResolveProfileForObservation(BotObservationBuilder.Build(view, 1), ctx);
                phases.Add((phase.ToString(), pricing.DynamicPricing.RemainingMainActionsInRound,
                    pricing.EvaluateDelta(new AssetDelta { Iron = 1 }, 8, false).TotalValue));
            }

            // 默认计分，无后续转换。比较等路费、总量 1 到 4 的资源组合，不假定它们同局可达。
            var comparisons = new List<ResourceComparisonSummary>();
            foreach (var phase in new[] { GamePhase.ResourceCollection, GamePhase.Cleanup })
            {
                view.Phase = phase;
                comparisons.Add(CompareResources(policy, view, self, ctx));
            }
            var targetValues = new List<(int Mine, int Theirs, double GiftScore, int TargetPoints)>();
            var target = view.Players.Single(p => p.PlayerId == 2);
            var gift = new BotCandidate();
            gift.DirectPlayerImpacts.Add(new DirectPlayerImpact { TargetPlayerId = 2, TargetDelta = new AssetDelta { Iron = 1 } });
            foreach (var (mine, theirs) in new[] { (5, 0), (5, 5), (0, 5), (0, 0) })
            {
                self.Resources = new ResourceSet { Iron = mine };
                target.Resources = new ResourceSet { Iron = theirs };
                var current = BotObservationBuilder.Build(view, 1);
                targetValues.Add((mine, theirs,
                    policy.ScoreCandidate(current, gift, ctx, null, null).FinalScore,
                    FinalScoringService.CalculateResourceScore(new ResourceSet { Iron = theirs + 1 })
                        - FinalScoringService.CalculateResourceScore(target.Resources)));
            }

            // 同一张手牌与相同协同条件。供应量过零触发 T4b，再回到原盘面。
            view.Round = 3;
            view.Phase = GamePhase.ActionRound1;
            self.ActedMainActionThisTurn = false;
            self.RemainingMainActionsThisTurn = 1;
            self.CityLocationId = "A-01";
            var hand = view.ItemZones.Zones.First(z => z.Zone.OwnerPlayerId == 1 &&
                z.Zone.TemplateId == "core.zone.character_hand").Zone;
            const string card = "operator.dorothy";
            view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "probe-hand-card",
                DefinitionId = card, TypeId = "core.operator_card", ZoneId = hand.ZoneId });
            var strategy = new StrategicContextService(session.MapQuery, policy.ValueProfile,
                session.ActiveCatalog.TextCatalog, session.EffectRegistry, session.ActiveCatalog.ContentDefinitions);
            var history = new List<(int Supply, string Trigger, double Preference, double Bonus)>();
            var context = new StrategicContext { SeatPlayerId = 1, Dirty = true, RouteStance = StrategicRouteStance.RedZone };
            foreach (int supply in new[] { 1, 0, 1, 0, 1 })
            {
                self.InfluenceSupply = supply;
                view.StateRevision++;
                var current = BotObservationBuilder.Build(view, 1);
                context = strategy.UpdateIfNeeded(context, current, policy.ResolveProfileForObservation(current, context));
                var candidate = new BotCandidate { EffectSummary = new CandidateEffectSummary { SourceDefinitionId = card } };
                context.RolePreferences.TryGetValue(card, out var preference);
                history.Add((supply, context.LastTriggerNode.ToString(), preference,
                    policy.ScoreCandidate(current, candidate, context, null, null).StrategicBonus));
            }

            var assertionFailures = new List<string>();
            var rsPhase = phases.First(p => p.Phase == nameof(GamePhase.RoundStart));
            var rcPhase = phases.First(p => p.Phase == nameof(GamePhase.ResourceCollection));
            var clPhase = phases.First(p => p.Phase == nameof(GamePhase.Cleanup));
            if (rsPhase.RemainingMainActionsInRound != 2)
                assertionFailures.Add($"T01: RoundStart RemainingMainActionsInRound expected 2, got {rsPhase.RemainingMainActionsInRound}");
            if (rcPhase.RemainingMainActionsInRound != 0)
                assertionFailures.Add($"T01: ResourceCollection RemainingMainActionsInRound expected 0, got {rcPhase.RemainingMainActionsInRound}");
            if (clPhase.RemainingMainActionsInRound != 0)
                assertionFailures.Add($"T01: Cleanup RemainingMainActionsInRound expected 0, got {clPhase.RemainingMainActionsInRound}");

            foreach (var cmp in comparisons)
            {
                if (cmp.Reversed != 0 || cmp.Tied != 0)
                    assertionFailures.Add($"T02: {cmp.Phase} scoring mismatch reversed={cmp.Reversed}, tied={cmp.Tied}");
            }

            var g50 = targetValues.First(x => x.Mine == 5 && x.Theirs == 0).GiftScore;
            var g55 = targetValues.First(x => x.Mine == 5 && x.Theirs == 5).GiftScore;
            var g05 = targetValues.First(x => x.Mine == 0 && x.Theirs == 5).GiftScore;
            var g00 = targetValues.First(x => x.Mine == 0 && x.Theirs == 0).GiftScore;
            if (Math.Abs(g50 - g00) > 1e-6)
                assertionFailures.Add($"T03: Opponent gift (theirs=0) varied with self inventory: mine=5 -> {g50:F6}, mine=0 -> {g00:F6}");
            if (Math.Abs(g55 - g05) > 1e-6)
                assertionFailures.Add($"T03: Opponent gift (theirs=5) varied with self inventory: mine=5 -> {g55:F6}, mine=0 -> {g05:F6}");
            if (!(g05 < g00 - 0.1))
                assertionFailures.Add($"T03: Opponent crossing VP threshold (theirs=5 -> {g05:F6}) should hurt self more than non-crossing (theirs=0 -> {g00:F6})");

            if (history.Count == 5)
            {
                if (Math.Abs(history[0].Preference - history[2].Preference) > 1e-6 ||
                    Math.Abs(history[0].Preference - history[4].Preference) > 1e-6)
                {
                    assertionFailures.Add($"T04: RolePreference drifted across identical states: {history[0].Preference:F4} -> {history[2].Preference:F4} -> {history[4].Preference:F4}");
                }
            }

            Console.WriteLine(JsonConvert.SerializeObject(new
            {
                Environment = ValueProfileFactory.ResolveRuleEnvironmentKey(view),
                vp.Profile.Ar1CharacterHoldThresholdScale, vp.Profile.FormulaTuning.RelationLambda,
                RelationBonus = relation,
                Phases = phases.Select(p => new { p.Phase, p.RemainingMainActionsInRound, p.SixthIron }),
                DefaultScoring = comparisons,
                RoleHistory = history.Select(h => new { h.Supply, h.Trigger, h.Preference, h.Bonus }),
                GiftOfOneIron = targetValues.Select(t => new { t.Mine, t.Theirs, t.GiftScore, t.TargetPoints }),
                AssertionMode = assertMode,
                AssertionPassed = assertionFailures.Count == 0,
                AssertionFailures = assertionFailures
            }, Formatting.Indented));
            return (assertMode && assertionFailures.Count > 0) ? 2 : 0;
        }

        private sealed class ResourceComparisonSummary
        {
            public string Phase;
            public int Decisive;
            public int Reversed;
            public int Tied;
            public object Example;
        }

        private static ResourceComparisonSummary CompareResources(TacticalDecisionService policy, GameStateView view,
            PlayerStateView self, StrategicContext ctx)
        {
            var choices = (from i in Enumerable.Range(0, 5)
                           from s in Enumerable.Range(0, 5)
                           from o in Enumerable.Range(0, 5)
                           where i + s + o >= 1 && i + s + o <= 4
                           select new AssetDelta { Iron = i, OriginiumShard = s, Originium = o }).ToArray();
            int decisive = 0, reversed = 0, tied = 0;
            double largestGap = 0;
            object example = null;
            for (int iron = 0; iron < 6; iron++)
            for (int shard = 0; shard < 8; shard++)
            for (int rock = 0; rock < 9; rock++)
            {
                self.Resources = new ResourceSet { Iron = iron, OriginiumShard = shard, Originium = rock };
                var observation = BotObservationBuilder.Build(view, 1);
                var results = choices.Select(d =>
                {
                    var after = new ResourceSet { Iron = iron + d.Iron, OriginiumShard = shard + d.OriginiumShard,
                        Originium = rock + d.Originium };
                    var candidate = new BotCandidate { EffectSummary = new CandidateEffectSummary { SelfDelta = d } };
                    return new { d.Iron, d.OriginiumShard, d.Originium,
                        Points = FinalScoringService.CalculateResourceScore(after) - FinalScoringService.CalculateResourceScore(self.Resources),
                        Value = policy.ScoreCandidate(observation, candidate, ctx, null, null).FinalScore };
                }).ToArray();
                foreach (var better in results)
                foreach (var worse in results)
                {
                    if (better.Points <= worse.Points) continue;
                    decisive++;
                    if (Math.Abs(better.Value - worse.Value) < 1e-8) tied++;
                    else if (better.Value < worse.Value)
                    {
                        reversed++;
                        if (worse.Value - better.Value > largestGap)
                        {
                            largestGap = worse.Value - better.Value;
                            example = new { iron, shard, rock, better, worse };
                        }
                    }
                }
            }
            return new ResourceComparisonSummary { Phase = view.Phase.ToString(), Decisive = decisive, Reversed = reversed, Tied = tied, Example = example };
        }
    }
}
