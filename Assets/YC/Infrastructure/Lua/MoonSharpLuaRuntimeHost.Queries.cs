using System;
using System.Collections.Generic;
using System.Linq;
using MoonSharp.Interpreter;

namespace YC.Infrastructure.Lua
{
    public sealed partial class MoonSharpLuaRuntimeHost
    {
        private static LuaSnapshotValue QueryCollection(LuaSnapshotValue root, string name, string api)
        {
            var value = root?.Get(name);
            if (value == null || value.Kind == LuaSnapshotValueKind.Null)
                throw new ScriptRuntimeException("nmc_query_snapshot_unavailable:" + api);
            return value;
        }

        private static void QueryStringArguments(CallbackArguments args, int count, string api)
        {
            if (args.Count != count) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);
            for (int i = 0; i < args.Count; i++)
                if (args[i].Type != DataType.String || args[i].String.Length > LuaQueryLimits.MaximumStringLength)
                    throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);
        }

        private static DynValue QueryRoutesBetween(Script script, LuaSnapshotValue root, CallbackArguments args, ExecutionGuard guard)
        {
            const string api = "Global.Map.GetRoutesBetween";
            guard.ThrowIfTimeExceeded(); QueryStringArguments(args, 2, api);
            var collection = QueryCollection(root, "routesBetween", api);
            var result = collection.Get(args[0].String).Get(args[1].String);
            return SnapshotToDynValue(script, result.Kind == LuaSnapshotValueKind.Null ? LuaSnapshotValue.Array(null) : result, guard, "nmc_read_only_snapshot");
        }

        private static DynValue QueryShortestDistances(Script script, LuaSnapshotValue root, CallbackArguments args, ExecutionGuard guard)
        {
            const string api = "Global.Map.GetShortestDistances";
            guard.ThrowIfTimeExceeded();
            if (args.Count != 1 || args[0].Type != DataType.Table)
                throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);

            var optionsTable = SnapshotValues(args[0].Table);
            List<string> rawTargets = null;
            string graphMode = "node";
            bool roadShortcut = false;
            string fromNode = string.Empty;

            foreach (var pair in optionsTable.Pairs)
            {
                guard.ThrowIfTimeExceeded();
                if (pair.Key.Type != DataType.String)
                    throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);
                string key = pair.Key.String;
                var val = pair.Value;
                if (key == "targets")
                {
                    if (val.Type != DataType.Table)
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":targets");
                    var tbl = SnapshotValues(val.Table);
                    rawTargets = new List<string>();
                    int pairCount = 0;
                    foreach (var item in tbl.Pairs)
                    {
                        pairCount++;
                        if (item.Key.Type != DataType.Number || item.Key.Number != Math.Floor(item.Key.Number) ||
                            item.Key.Number < 1 || item.Key.Number > tbl.Length ||
                            item.Value.Type != DataType.String || string.IsNullOrEmpty(item.Value.String) ||
                            item.Value.String.Length > LuaQueryLimits.MaximumStringLength)
                            throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":targets");
                        if (pairCount > LuaQueryLimits.MaximumFilterValues)
                            throw new ScriptRuntimeException("nmc_query_filter_limit:" + api + ":targets");
                    }
                    if (pairCount != tbl.Length || tbl.Length == 0)
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":targets");
                    for (int i = 1; i <= tbl.Length; i++) rawTargets.Add(tbl.Get(i).String);
                }
                else if (key == "graphMode")
                {
                    if (val.Type != DataType.String || (val.String != "node" && val.String != "location"))
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":graphMode");
                    graphMode = val.String;
                }
                else if (key == "roadShortcut")
                {
                    if (val.Type != DataType.Boolean)
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":roadShortcut");
                    roadShortcut = val.Boolean;
                }
                else if (key == "fromNode")
                {
                    if (val.Type != DataType.String || val.String.Length > LuaQueryLimits.MaximumStringLength)
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":fromNode");
                    fromNode = val.String;
                }
                else
                {
                    throw new ScriptRuntimeException("nmc_query_unknown_filter:" + api + ":" + key);
                }
            }
            if (rawTargets == null || rawTargets.Count == 0)
                throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":targets");

            var locations = QueryCollection(root, "locations", api).Items;
            var routes = QueryCollection(root, "routes", api).Items;
            var openIds = new HashSet<string>(StringComparer.Ordinal);
            var openSnap = root.Get("openLocationIds");
            if (openSnap.Kind == LuaSnapshotValueKind.Array)
                foreach (var x in openSnap.Items) if (!string.IsNullOrEmpty(x.StringValue)) openIds.Add(x.StringValue);
            var redIds = new HashSet<string>(StringComparer.Ordinal);
            var redSnap = root.Get("redZoneLocationIds");
            if (redSnap.Kind == LuaSnapshotValueKind.Array)
                foreach (var x in redSnap.Items) if (!string.IsNullOrEmpty(x.StringValue)) redIds.Add(x.StringValue);

            var openLocs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var loc in locations)
            {
                string lid = loc.Get("locationId").StringValue;
                if (!string.IsNullOrEmpty(lid) && (!redIds.Contains(lid) || openIds.Contains(lid)))
                    openLocs.Add(lid);
            }

            var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void AddEdge(string a, string b)
            {
                if (a == b) return;
                if (!adj.TryGetValue(a, out var list)) { list = new List<string>(); adj[a] = list; }
                if (!list.Contains(b)) list.Add(b);
            }

            var validNodes = new HashSet<string>(StringComparer.Ordinal);
            bool locationOnly = graphMode == "location";
            foreach (string lid in openLocs)
                validNodes.Add(locationOnly ? lid : "loc:" + lid);

            foreach (var route in routes)
            {
                string rid = route.Get("routeId").StringValue;
                if (string.IsNullOrEmpty(rid)) continue;
                bool hasRoad = route.Get("hasRoad").Kind == LuaSnapshotValueKind.Boolean && route.Get("hasRoad").BooleanValue;
                var covSnap = route.Get("coveredLocationIds");
                var openCov = new List<string>();
                if (covSnap.Kind == LuaSnapshotValueKind.Array && covSnap.Items.Count > 0)
                {
                    foreach (var item in covSnap.Items)
                    {
                        string lid = item.StringValue;
                        if (!string.IsNullOrEmpty(lid) && openLocs.Contains(lid) && !openCov.Contains(lid))
                            openCov.Add(lid);
                    }
                }
                else
                {
                    foreach (string lid in new[] { route.Get("fromLocationId").StringValue, route.Get("toLocationId").StringValue })
                        if (!string.IsNullOrEmpty(lid) && openLocs.Contains(lid) && !openCov.Contains(lid))
                            openCov.Add(lid);
                }

                if (locationOnly)
                {
                    for (int a = 0; a < openCov.Count; a++)
                        for (int b = 0; b < openCov.Count; b++)
                            if (a != b) AddEdge(openCov[a], openCov[b]);
                }
                else if (roadShortcut && hasRoad)
                {
                    for (int a = 0; a < openCov.Count; a++)
                        for (int b = 0; b < openCov.Count; b++)
                            if (a != b) AddEdge("loc:" + openCov[a], "loc:" + openCov[b]);
                }
                else if (openCov.Count > 0)
                {
                    string rk = "route:" + rid;
                    validNodes.Add(rk);
                    for (int a = 0; a < openCov.Count; a++)
                    {
                        string lk = "loc:" + openCov[a];
                        AddEdge(lk, rk);
                        AddEdge(rk, lk);
                    }
                }
            }

            string NormalizeKey(string raw)
            {
                if (string.IsNullOrEmpty(raw)) return string.Empty;
                if (locationOnly)
                    return raw.StartsWith("loc:", StringComparison.Ordinal) ? raw.Substring(4) : raw;
                if (raw.StartsWith("loc:", StringComparison.Ordinal) || raw.StartsWith("route:", StringComparison.Ordinal))
                    return raw;
                return openLocs.Contains(raw) ? "loc:" + raw : raw;
            }

            var dist = new Dictionary<string, int>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            foreach (string rawTarget in rawTargets)
            {
                string nk = NormalizeKey(rawTarget);
                if (validNodes.Contains(nk) && !dist.ContainsKey(nk))
                {
                    dist[nk] = 0;
                    queue.Enqueue(nk);
                }
            }

            while (queue.Count > 0)
            {
                string u = queue.Dequeue();
                int nd = dist[u] + 1;
                if (adj.TryGetValue(u, out var neighbors))
                {
                    for (int i = 0; i < neighbors.Count; i++)
                    {
                        string v = neighbors[i];
                        if (!dist.ContainsKey(v))
                        {
                            dist[v] = nd;
                            queue.Enqueue(v);
                        }
                    }
                }
            }

            var distEntries = dist
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new LuaSnapshotEntry(kv.Key, LuaSnapshotValue.Integer(kv.Value)))
                .ToList();

            var nextNodeItems = new List<LuaSnapshotValue>();
            LuaSnapshotValue fromDistance = LuaSnapshotValue.Null;
            if (!string.IsNullOrEmpty(fromNode))
            {
                string fn = NormalizeKey(fromNode);
                if (dist.TryGetValue(fn, out int dFrom))
                {
                    fromDistance = LuaSnapshotValue.Integer(dFrom);
                    if (dFrom > 0 && adj.TryGetValue(fn, out var neighbors))
                    {
                        foreach (string nb in neighbors.Where(v => dist.TryGetValue(v, out int dv) && dv == dFrom - 1).OrderBy(v => v, StringComparer.Ordinal))
                            nextNodeItems.Add(LuaSnapshotValue.String(nb));
                    }
                }
            }

            var entries = new List<LuaSnapshotEntry>
            {
                new LuaSnapshotEntry("distances", LuaSnapshotValue.Object(distEntries)),
                new LuaSnapshotEntry("nextNodes", LuaSnapshotValue.Array(nextNodeItems))
            };
            if (fromDistance.Kind != LuaSnapshotValueKind.Null)
                entries.Add(new LuaSnapshotEntry("distance", fromDistance));
            return SnapshotToDynValue(script, LuaSnapshotValue.Object(entries), guard, "nmc_read_only_snapshot");
        }

        private static DynValue QueryFilteredCollection(Script script, LuaSnapshotValue root, CallbackArguments args,
            string name, string api, ExecutionGuard guard)
        {
            guard.ThrowIfTimeExceeded();
            string[] allowed = name == "instances" ? new[] { "id", "definitionId", "typeId", "contentType", "zoneId", "owner", "controller", "slotId", "tag", "includeDescendants", "limit" } :
                name == "zones" ? new[] { "id", "templateId", "localZoneId", "parentId", "owner", "includeDescendants", "limit" } :
                new[] { "influenceId", "ownerPlayerId", "owner", "locationId", "routeId", "slotId", "slotIds", "limit" };
            var filters = ReadQueryFilter(args, api, guard, allowed);
            bool descendants = filters.TryGetValue("includeDescendants", out var include) && include.BooleanValue;
            string scopeKey = name == "instances" ? "zoneId" : "parentId";
            if (filters.ContainsKey("includeDescendants") && !filters.ContainsKey(scopeKey))
                throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":includeDescendants");
            var values = QueryCollection(root, name, api);
            if (values.Kind != LuaSnapshotValueKind.Array) throw new ScriptRuntimeException("nmc_query_snapshot_unavailable:" + api);
            var zones = descendants ? QueryCollection(root, "zones", api).Items.ToDictionary(z => z.Get("id").StringValue, StringComparer.Ordinal) : null;
            var instances = descendants ? QueryCollection(root, "instances", api).Items.ToDictionary(i => i.Get("id").StringValue, StringComparer.Ordinal) : null;
            var result = new List<LuaSnapshotValue>();
            int limit = filters.TryGetValue("limit", out var maximum) ? (int)maximum.IntegerValue : LuaQueryLimits.MaximumResults;
            foreach (var value in values.Items)
            {
                guard.ThrowIfTimeExceeded(); bool matches = true;
                foreach (var filter in filters)
                {
                    if (filter.Key == "limit" || filter.Key == "includeDescendants") continue;
                    if (filter.Key == "slotIds") matches = filter.Value.Items.Any(id => id.StringValue == value.Get("slotId").StringValue);
                    else if (filter.Key == "tag")
                        matches = InstanceDefinitionValue(root, value, "tags").Items.Any(tag => tag.StringValue == filter.Value.StringValue);
                    else if (descendants && filter.Key == scopeKey)
                        matches = name == "instances" ? IsWithinQueryZone(value.Get("zoneId").StringValue, filter.Value.StringValue, zones, instances, guard) :
                            value.Get("id").StringValue != filter.Value.StringValue && IsWithinQueryZone(value.Get("id").StringValue, filter.Value.StringValue, zones, instances, guard);
                    else
                    {
                        var actual = filter.Key == "contentType" ? InstanceDefinitionValue(root, value, "contentType") : value.Get(filter.Key);
                        matches = actual.Kind == LuaSnapshotValueKind.String && actual.StringValue == filter.Value.StringValue;
                    }
                    if (!matches) break;
                }
                if (!matches) continue;
                if (result.Count == limit)
                {
                    if (filters.ContainsKey("limit")) break;
                    throw new ScriptRuntimeException("nmc_query_result_limit:" + api);
                }
                result.Add(value);
            }
            return SnapshotToDynValue(script, LuaSnapshotValue.Array(result), guard, "nmc_read_only_snapshot");
        }

        private static LuaSnapshotValue InstanceDefinitionValue(LuaSnapshotValue root, LuaSnapshotValue instance, string field)
        {
            var value = instance.Get(field);
            if (value.Kind != LuaSnapshotValueKind.Null) return value;
            var definition = root.Get("definitions").Items.FirstOrDefault(d => d.Get("id").StringValue == instance.Get("definitionId").StringValue);
            return definition?.Get(field) ?? LuaSnapshotValue.Null;
        }

        private static bool IsWithinQueryZone(string current, string ancestor, Dictionary<string, LuaSnapshotValue> zones,
            Dictionary<string, LuaSnapshotValue> instances, ExecutionGuard guard)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrEmpty(current) && visited.Add(current))
            {
                guard.ThrowIfTimeExceeded();
                if (current == ancestor) return true;
                if (!zones.TryGetValue(current, out var zone)) return false;
                string parent = zone.Get("parentId").StringValue;
                if (zone.Get("parentKind").StringValue == "Item")
                {
                    if (parent == ancestor) return true;
                    current = instances.TryGetValue(parent, out var carrier) ? carrier.Get("zoneId").StringValue : null;
                }
                else current = zones.ContainsKey(parent ?? "") ? parent : null;
            }
            return false;
        }

        private static Dictionary<string, LuaSnapshotValue> ReadQueryFilter(CallbackArguments args, string api, ExecutionGuard guard, string[] allowed)
        {
            var result = new Dictionary<string, LuaSnapshotValue>(StringComparer.Ordinal);
            if (args.Count == 0) return result;
            if (args.Count != 1 || args[0].Type != DataType.Table) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);
            foreach (var pair in SnapshotValues(args[0].Table).Pairs)
            {
                guard.ThrowIfTimeExceeded();
                if (pair.Key.Type != DataType.String) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api);
                string key = pair.Key.String;
                if (!allowed.Contains(key)) throw new ScriptRuntimeException("nmc_query_unknown_filter:" + api + ":" + key);
                if (result.Count >= 16) throw new ScriptRuntimeException("nmc_query_filter_limit:" + api);
                var value = pair.Value;
                if (key == "includeDescendants")
                {
                    if (value.Type != DataType.Boolean) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":" + key);
                    result.Add(key, LuaSnapshotValue.Boolean(value.Boolean));
                }
                else if (key == "limit")
                {
                    if (value.Type != DataType.Number || value.Number != Math.Floor(value.Number) || value.Number < 1 || value.Number > LuaQueryLimits.MaximumResults)
                        throw new ScriptRuntimeException("nmc_query_filter_limit:" + api + ":limit");
                    result.Add(key, LuaSnapshotValue.Integer((int)value.Number));
                }
                else if (key == "slotIds")
                {
                    if (value.Type != DataType.Table) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":slotIds");
                    var table = SnapshotValues(value.Table); var seen = new HashSet<string>(StringComparer.Ordinal); var items = new List<LuaSnapshotValue>();
                    foreach (var item in table.Pairs)
                    {
                        guard.ThrowIfTimeExceeded();
                        if (item.Key.Type != DataType.Number || item.Key.Number != Math.Floor(item.Key.Number) || item.Key.Number < 1 || item.Key.Number > table.Length ||
                            item.Value.Type != DataType.String || item.Value.String.Length > LuaQueryLimits.MaximumStringLength || !seen.Add(item.Value.String))
                            throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":slotIds");
                        if (seen.Count > LuaQueryLimits.MaximumFilterValues) throw new ScriptRuntimeException("nmc_query_filter_limit:" + api + ":slotIds");
                    }
                    if (seen.Count != table.Length) throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":slotIds");
                    for (int i = 1; i <= table.Length; i++) items.Add(LuaSnapshotValue.String(table.Get(i).String));
                    result.Add(key, LuaSnapshotValue.Array(items));
                }
                else
                {
                    if (value.Type != DataType.String || value.String.Length > LuaQueryLimits.MaximumStringLength)
                        throw new ScriptRuntimeException("nmc_query_invalid_arguments:" + api + ":" + key);
                    result.Add(key, LuaSnapshotValue.String(value.String));
                }
            }
            return result;
        }
    }
}
