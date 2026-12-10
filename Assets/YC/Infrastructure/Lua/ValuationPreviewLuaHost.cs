using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MoonSharp.Interpreter;
using YC.Domain.Effects;
using YC.Domain.State;

namespace YC.Infrastructure.Lua
{
    public sealed partial class MoonSharpLuaRuntimeHost
    {
        private const int MaxValuationPreviewEffectsTotal = 48;
        private const int MaxValuationPreviewTablesTotal = 512;

        private LuaInvocationResult NormalizeValuationPreviewResponse(
            LuaScriptDefinition definition,
            LuaInvocationContext context,
            DynValue raw)
        {
            if (raw == null || raw.IsNil())
            {
                return LuaInvocationResult.ValuationPreviewSuccess(definition, null);
            }
            if (raw.Type != DataType.Table)
            {
                return LuaInvocationResult.Failure(definition, LuaFailureCode.InvalidReturnShape, "valuation_preview_table_required");
            }

            var rootTable = SnapshotValues(raw.Table);
            if (!rootTable.Pairs.Any())
            {
                return LuaInvocationResult.ValuationPreviewSuccess(definition, null);
            }

            try
            {
                int totalEffects = 0;
                int totalTables = 0;
                var activeTables = new HashSet<Table>(TableReferenceComparer.Instance);
                var node = ParseValuationPreviewNode(raw, context, depth: 0, activeTables, ref totalEffects, ref totalTables, out var code, out string diag);
                if (node == null)
                {
                    return LuaInvocationResult.Failure(definition, code == LuaFailureCode.None ? LuaFailureCode.InvalidReturnShape : code, diag);
                }
                return LuaInvocationResult.ValuationPreviewSuccess(definition, node);
            }
            catch (Exception error) when (error is ArgumentException || error is OverflowException || error is ScriptRuntimeException)
            {
                return LuaInvocationResult.Failure(definition, LuaFailureCode.InvalidReturnShape, SanitizeDiagnostic(error.Message));
            }
        }

        private static LuaValuationPreviewNode ParseValuationPreviewNode(
            DynValue value,
            LuaInvocationContext context,
            int depth,
            HashSet<Table> activeTables,
            ref int totalEffects,
            ref int totalTables,
            out LuaFailureCode code,
            out string diagnostic)
        {
            code = LuaFailureCode.None;
            diagnostic = string.Empty;

            if (depth > ValuationPreviewNode.MaxDepth)
            {
                code = LuaFailureCode.TableDepthExceeded;
                diagnostic = "valuation_preview_depth_exceeded";
                return null;
            }
            if (value == null || value.Type != DataType.Table)
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_node_table_required";
                return null;
            }
            var table = SnapshotValues(value.Table);
            if (++totalTables > MaxValuationPreviewTablesTotal)
            {
                code = LuaFailureCode.TableEntryLimitExceeded;
                diagnostic = "valuation_preview_table_limit_exceeded";
                return null;
            }
            if (!activeTables.Add(table))
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_cycle_detected";
                return null;
            }

            try
            {
                var node = new LuaValuationPreviewNode();
                bool sawProtocolVersion = false;

                foreach (var pair in table.Pairs)
                {
                    if (pair.Key.Type != DataType.String)
                    {
                        code = LuaFailureCode.UnexpectedField;
                        diagnostic = "valuation_preview_named_fields_required";
                        return null;
                    }
                    string name = pair.Key.String;
                    var v = pair.Value;
                    if (v.IsNil()) continue;

                    switch (name)
                    {
                        case "protocolVersion":
                            if (!TryReadPreviewInt(v, out int ver) || ver != ValuationPreviewNode.CurrentProtocolVersion)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_protocol_version_unsupported";
                                return null;
                            }
                            node.ProtocolVersion = ver;
                            sawProtocolVersion = true;
                            break;

                        case "id":
                            if (v.Type != DataType.String)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_id_invalid";
                                return null;
                            }
                            node.Id = v.String ?? string.Empty;
                            break;

                        case "mode":
                            if (v.Type != DataType.String)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_mode_invalid";
                                return null;
                            }
                            string normMode = ValuationPreviewModes.Normalize(v.String);
                            if (string.IsNullOrEmpty(normMode))
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_mode_invalid:" + v.String;
                                return null;
                            }
                            node.Mode = normMode;
                            break;

                        case "weight":
                            if (v.Type != DataType.Number || double.IsNaN(v.Number) || double.IsInfinity(v.Number) || v.Number <= 0.0)
                            {
                                code = LuaFailureCode.OutOfBounds;
                                diagnostic = "valuation_preview_weight_invalid";
                                return null;
                            }
                            node.Weight = v.Number;
                            break;

                        case "rolls":
                            if (!TryReadPreviewInt(v, out int rolls) || rolls < 1 || rolls > ValuationPreviewNode.MaxRolls)
                            {
                                code = LuaFailureCode.OutOfBounds;
                                diagnostic = "valuation_preview_rolls_invalid";
                                return null;
                            }
                            node.Rolls = rolls;
                            break;

                        case "optional":
                            if (v.Type != DataType.Boolean)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_optional_invalid";
                                return null;
                            }
                            node.Optional = v.Boolean;
                            break;

                        case "effects":
                            if (v.Type != DataType.Table)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_effects_array_required";
                                return null;
                            }
                            if (!ReadPreviewEffectsArray(v.Table, context, node.Effects, activeTables, ref totalEffects, ref totalTables, out code, out diagnostic))
                            {
                                return null;
                            }
                            break;

                        case "summary":
                            if (v.Type != DataType.Table)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_summary_table_required";
                                return null;
                            }
                            var summary = ReadPreviewSummary(v.Table, activeTables, ref totalTables, out code, out diagnostic);
                            if (summary == null) return null;
                            node.Summary = summary;
                            break;

                        case "branches":
                            if (v.Type != DataType.Table)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_branches_array_required";
                                return null;
                            }
                            var branchTable = SnapshotValues(v.Table);
                            if (++totalTables > MaxValuationPreviewTablesTotal)
                            {
                                code = LuaFailureCode.TableEntryLimitExceeded;
                                diagnostic = "valuation_preview_table_limit_exceeded";
                                return null;
                            }
                            if (!activeTables.Add(branchTable))
                            {
                                code = LuaFailureCode.InvalidReturnShape;
                                diagnostic = "valuation_preview_cycle_detected";
                                return null;
                            }
                            try
                            {
                                if (!TryReadSequentialArray(branchTable, ValuationPreviewNode.MaxBranchesPerNode, out var branchItems, out diagnostic))
                                {
                                    code = LuaFailureCode.InvalidFieldType;
                                    return null;
                                }
                                for (int i = 0; i < branchItems.Count; i++)
                                {
                                    var child = ParseValuationPreviewNode(branchItems[i], context, depth + 1, activeTables, ref totalEffects, ref totalTables, out code, out diagnostic);
                                    if (child == null) return null;
                                    node.Branches.Add(child);
                                }
                            }
                            finally
                            {
                                activeTables.Remove(branchTable);
                            }
                            break;

                        default:
                            code = LuaFailureCode.UnexpectedField;
                            diagnostic = "valuation_preview_unknown_field:" + name;
                            return null;
                    }
                }

                if (depth == 0 && !sawProtocolVersion)
                {
                    node.ProtocolVersion = ValuationPreviewNode.CurrentProtocolVersion;
                }

                if (node.Effects.Count == 0 && node.Summary == null && node.Branches.Count == 0)
                {
                    code = LuaFailureCode.InvalidReturnShape;
                    diagnostic = "valuation_preview_empty_node";
                    return null;
                }

                return node;
            }
            finally
            {
                activeTables.Remove(table);
            }
        }

        private static bool ReadPreviewEffectsArray(
            Table rawTable,
            LuaInvocationContext context,
            List<LuaEffectSpec> output,
            HashSet<Table> activeTables,
            ref int totalEffects,
            ref int totalTables,
            out LuaFailureCode code,
            out string diagnostic)
        {
            code = LuaFailureCode.None;
            diagnostic = string.Empty;
            var table = SnapshotValues(rawTable);
            if (++totalTables > MaxValuationPreviewTablesTotal)
            {
                code = LuaFailureCode.TableEntryLimitExceeded;
                diagnostic = "valuation_preview_table_limit_exceeded";
                return false;
            }
            if (!activeTables.Add(table))
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_cycle_detected";
                return false;
            }
            try
            {
                if (!TryReadSequentialArray(table, MaxValuationPreviewEffectsTotal, out var items, out diagnostic))
                {
                    code = LuaFailureCode.InvalidReturnShape;
                    return false;
                }
                for (int i = 0; i < items.Count; i++)
                {
                    if (++totalEffects > MaxValuationPreviewEffectsTotal)
                    {
                        code = LuaFailureCode.ReturnLimitExceeded;
                        diagnostic = "valuation_preview_effect_limit_exceeded";
                        return false;
                    }
                    if (!TryNormalizeEffect(items[i], context, out var effect, out code, out diagnostic))
                    {
                        return false;
                    }
                    output.Add(effect);
                }
                return true;
            }
            finally
            {
                activeTables.Remove(table);
            }
        }

        private static ValuationPreviewSummary ReadPreviewSummary(
            Table rawTable,
            HashSet<Table> activeTables,
            ref int totalTables,
            out LuaFailureCode code,
            out string diagnostic)
        {
            code = LuaFailureCode.None;
            diagnostic = string.Empty;
            var table = SnapshotValues(rawTable);
            if (++totalTables > MaxValuationPreviewTablesTotal)
            {
                code = LuaFailureCode.TableEntryLimitExceeded;
                diagnostic = "valuation_preview_table_limit_exceeded";
                return null;
            }
            if (!activeTables.Add(table))
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_cycle_detected";
                return null;
            }
            try
            {
                var summary = new ValuationPreviewSummary();
                foreach (var pair in table.Pairs)
                {
                    if (pair.Key.Type != DataType.String)
                    {
                        code = LuaFailureCode.UnexpectedField;
                        diagnostic = "valuation_preview_summary_named_fields_required";
                        return null;
                    }
                    string name = pair.Key.String;
                    var v = pair.Value;
                    if (v.IsNil()) continue;

                    switch (name)
                    {
                        case "delta":
                            if (v.Type != DataType.Table)
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_delta_table_required";
                                return null;
                            }
                            var delta = ReadPreviewDelta(v.Table, activeTables, ref totalTables, out code, out diagnostic);
                            if (delta == null) return null;
                            summary.Delta = delta;
                            break;

                        case "mechanismBonus":
                            if (v.Type != DataType.Number || double.IsNaN(v.Number) || double.IsInfinity(v.Number))
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_bonus_invalid";
                                return null;
                            }
                            summary.MechanismBonus = v.Number;
                            break;

                        case "isExchange":
                            if (v.Type != DataType.Boolean) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_bool_invalid:" + name; return null; }
                            summary.IsExchange = v.Boolean;
                            break;

                        case "isOptional":
                            if (v.Type != DataType.Boolean) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_bool_invalid:" + name; return null; }
                            summary.IsOptional = v.Boolean;
                            break;

                        case "includesWholeActionBudget":
                            if (v.Type != DataType.Boolean) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_bool_invalid:" + name; return null; }
                            summary.IncludesWholeActionBudget = v.Boolean;
                            break;

                        case "consumesMainAction":
                            if (v.Type != DataType.Boolean) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_bool_invalid:" + name; return null; }
                            summary.ConsumesMainAction = v.Boolean;
                            break;

                        case "extraActionCount":
                            if (!TryReadPreviewInt(v, out int extra)) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_int_invalid:" + name; return null; }
                            summary.ExtraActionCount = extra;
                            break;

                        case "opponentImpacts":
                            if (v.Type != DataType.Table) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_opponents_array_required"; return null; }
                            var impTable = SnapshotValues(v.Table);
                            if (++totalTables > MaxValuationPreviewTablesTotal)
                            {
                                code = LuaFailureCode.TableEntryLimitExceeded;
                                diagnostic = "valuation_preview_table_limit_exceeded";
                                return null;
                            }
                            if (!activeTables.Add(impTable))
                            {
                                code = LuaFailureCode.InvalidReturnShape;
                                diagnostic = "valuation_preview_cycle_detected";
                                return null;
                            }
                            try
                            {
                                if (!TryReadSequentialArray(impTable, 8, out var impItems, out diagnostic)) { code = LuaFailureCode.InvalidFieldType; return null; }
                                for (int i = 0; i < impItems.Count; i++)
                                {
                                    if (impItems[i].Type != DataType.Table) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_opponent_table_required"; return null; }
                                    var imp = ReadOpponentImpact(impItems[i].Table, activeTables, ref totalTables, out code, out diagnostic);
                                    if (imp == null) return null;
                                    summary.OpponentImpacts.Add(imp);
                                }
                            }
                            finally
                            {
                                activeTables.Remove(impTable);
                            }
                            break;

                        default:
                            code = LuaFailureCode.UnexpectedField;
                            diagnostic = "valuation_preview_summary_unknown_field:" + name;
                            return null;
                    }
                }
                return summary;
            }
            finally
            {
                activeTables.Remove(table);
            }
        }

        private static ValuationPreviewOpponentImpact ReadOpponentImpact(
            Table rawTable,
            HashSet<Table> activeTables,
            ref int totalTables,
            out LuaFailureCode code,
            out string diagnostic)
        {
            code = LuaFailureCode.None;
            diagnostic = string.Empty;
            var table = SnapshotValues(rawTable);
            if (++totalTables > MaxValuationPreviewTablesTotal)
            {
                code = LuaFailureCode.TableEntryLimitExceeded;
                diagnostic = "valuation_preview_table_limit_exceeded";
                return null;
            }
            if (!activeTables.Add(table))
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_cycle_detected";
                return null;
            }
            try
            {
                var imp = new ValuationPreviewOpponentImpact();
                foreach (var pair in table.Pairs)
                {
                    if (pair.Key.Type != DataType.String) { code = LuaFailureCode.UnexpectedField; diagnostic = "valuation_preview_opponent_named_required"; return null; }
                    string name = pair.Key.String;
                    var v = pair.Value;
                    if (v.IsNil()) continue;
                    switch (name)
                    {
                        case "playerId":
                            if (v.Type == DataType.Number && TryReadPreviewInt(v, out int pidNum))
                            {
                                if (pidNum < 0)
                                {
                                    code = LuaFailureCode.OutOfBounds;
                                    diagnostic = "valuation_preview_opponent_player_invalid";
                                    return null;
                                }
                                imp.PlayerId = pidNum;
                            }
                            else if (v.Type == DataType.String)
                            {
                                string s = v.String ?? string.Empty;
                                if (s.StartsWith("p", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
                                if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pidStr) || pidStr < 0)
                                {
                                    code = pidStr < 0 ? LuaFailureCode.OutOfBounds : LuaFailureCode.InvalidFieldType;
                                    diagnostic = "valuation_preview_opponent_player_invalid";
                                    return null;
                                }
                                imp.PlayerId = pidStr;
                            }
                            else
                            {
                                code = LuaFailureCode.InvalidFieldType;
                                diagnostic = "valuation_preview_opponent_player_invalid";
                                return null;
                            }
                            break;

                        case "delta":
                            if (v.Type != DataType.Table) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_delta_table_required"; return null; }
                            var d = ReadPreviewDelta(v.Table, activeTables, ref totalTables, out code, out diagnostic);
                            if (d == null) return null;
                            imp.Delta = d;
                            break;

                        case "isUnknownAmount":
                            if (v.Type != DataType.Boolean) { code = LuaFailureCode.InvalidFieldType; diagnostic = "valuation_preview_bool_invalid:isUnknownAmount"; return null; }
                            imp.IsUnknownAmount = v.Boolean;
                            break;

                        default:
                            code = LuaFailureCode.UnexpectedField;
                            diagnostic = "valuation_preview_opponent_unknown_field:" + name;
                            return null;
                    }
                }
                return imp;
            }
            finally
            {
                activeTables.Remove(table);
            }
        }

        private static ValuationPreviewDelta ReadPreviewDelta(
            Table rawTable,
            HashSet<Table> activeTables,
            ref int totalTables,
            out LuaFailureCode code,
            out string diagnostic)
        {
            code = LuaFailureCode.None;
            diagnostic = string.Empty;
            var table = SnapshotValues(rawTable);
            if (++totalTables > MaxValuationPreviewTablesTotal)
            {
                code = LuaFailureCode.TableEntryLimitExceeded;
                diagnostic = "valuation_preview_table_limit_exceeded";
                return null;
            }
            if (!activeTables.Add(table))
            {
                code = LuaFailureCode.InvalidReturnShape;
                diagnostic = "valuation_preview_cycle_detected";
                return null;
            }
            try
            {
                var d = new ValuationPreviewDelta();
                foreach (var pair in table.Pairs)
                {
                    if (pair.Key.Type != DataType.String)
                    {
                        code = LuaFailureCode.UnexpectedField;
                        diagnostic = "valuation_preview_delta_named_fields_required";
                        return null;
                    }
                    var v = pair.Value;
                    if (v.IsNil()) continue;
                    if (!TryReadPreviewInt(v, out int val))
                    {
                        code = LuaFailureCode.InvalidFieldType;
                        diagnostic = "valuation_preview_delta_int_invalid:" + pair.Key.String;
                        return null;
                    }
                    string k = pair.Key.String.Trim().Replace("_", string.Empty).ToLowerInvariant();
                    switch (k)
                    {
                        case "originium": d.Originium = val; break;
                        case "originiumshard": d.OriginiumShard = val; break;
                        case "iron": d.Iron = val; break;
                        case "pureoriginium": d.PureOriginium = val; break;
                        case "goldvoucher": case "gold": d.GoldVoucher = val; break;
                        case "score": d.Score = val; break;
                        case "placeinfluence": case "placeinfluencecount": d.PlaceInfluence = val; break;
                        case "removeinfluence": case "removeinfluencecount": d.RemoveInfluence = val; break;
                        case "removeowninfluence": case "removeowninfluencecount": d.RemoveOwnInfluence = val; break;
                        case "delayedremoveowninfluence": case "delayedremoveowninfluencecount": d.DelayedRemoveOwnInfluence = val; break;
                        case "replaceinfluence": case "replaceinfluencecount": d.ReplaceInfluence = val; break;
                        case "moveinfluence": case "moveinfluencecount": d.MoveInfluence = val; break;
                        case "mainaction": case "mainactioncount": d.MainAction = val; break;
                        case "enterpriseupgrade": case "enterpriseupgradecount": d.EnterpriseUpgrade = val; break;
                        case "enterprisespecial": case "enterprisespecialcount": d.EnterpriseSpecial = val; break;
                        case "covercharacter": case "covercharactercount": d.CoverCharacter = val; break;
                        case "buildfacility": case "buildfacilitycount": d.BuildFacility = val; break;
                        default:
                            code = LuaFailureCode.UnexpectedField;
                            diagnostic = "valuation_preview_delta_unknown_field:" + pair.Key.String;
                            return null;
                    }
                }
                return d;
            }
            finally
            {
                activeTables.Remove(table);
            }
        }

        private static bool TryReadPreviewInt(DynValue v, out int result)
        {
            result = 0;
            if (v == null || v.Type != DataType.Number || double.IsNaN(v.Number) || double.IsInfinity(v.Number))
                return false;
            if (Math.Truncate(v.Number) != v.Number || v.Number < int.MinValue || v.Number > int.MaxValue)
                return false;
            result = (int)v.Number;
            return true;
        }

        private static bool TryReadSequentialArray(Table table, int maxItems, out List<DynValue> items, out string diagnostic)
        {
            items = new List<DynValue>();
            diagnostic = string.Empty;
            var pairs = table.Pairs.ToList();
            if (pairs.Count == 0) return true;
            if (pairs.Count > maxItems)
            {
                diagnostic = "valuation_preview_array_limit_exceeded";
                return false;
            }
            if (pairs.Count != table.Length || pairs.Any(p => p.Key.Type != DataType.Number || p.Key.Number < 1 || p.Key.Number > pairs.Count || Math.Truncate(p.Key.Number) != p.Key.Number))
            {
                diagnostic = "valuation_preview_array_must_be_sequential";
                return false;
            }
            for (int i = 1; i <= table.Length; i++)
            {
                items.Add(table.Get(i));
            }
            return true;
        }
    }
}
