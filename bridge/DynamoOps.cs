using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Dynamo.Graph.Connectors;
using Dynamo.Graph.Nodes;
using Dynamo.Graph.Workspaces;
using Dynamo.Models;
using Dynamo.ViewModels;
using ProtoCore.Mirror;

namespace DynamoMcpBridge
{
    /// <summary>All operations the bridge exposes. Every method runs on Dynamo's UI thread.</summary>
    public class DynamoOps
    {
        private readonly DynamoViewModel _vm;
        private readonly DynamoModel _model;
        private readonly BridgeConfig _cfg;

        public DynamoOps(DynamoViewModel vm, BridgeConfig cfg) { _vm = vm; _model = vm.Model; _cfg = cfg; }

        private WorkspaceModel Ws => _model.CurrentWorkspace;

        public async Task<object> Invoke(string method, JsonElement p)
        {
            switch (method)
            {
                case "status": return Status();
                case "open_graph": return OpenGraph(Str(p, "path"));
                case "new_graph": return NewGraph(BoolOpt(p, "discard_changes", false));
                case "save_graph": return SaveGraph(StrOpt(p, "path"));
                case "get_graph": return GetGraph(IntOpt(p, "max_items", 20), BoolOpt(p, "include_values", true));
                case "list_inputs": return ListInputs();
                case "set_input": return SetInput(Str(p, "node"), p.GetProperty("value"));
                case "run": return await Run(IntOpt(p, "timeout_sec", 300), IntOpt(p, "max_items", 50), true);
                case "get_outputs": return GetOutputs(IntOpt(p, "max_items", 50), StrOpt(p, "node"));
                case "get_node_value": return GetNodeValue(Str(p, "node"), IntOpt(p, "max_items", 100));
                case "search_nodes": return SearchNodes(Str(p, "query"), IntOpt(p, "limit", 15));
                case "create_node": return CreateNode(Str(p, "creation_name"), DblOpt(p, "x", double.NaN), DblOpt(p, "y", double.NaN));
                case "connect": return Connect(Str(p, "from_node"), PortRef(p, "from_port"), Str(p, "to_node"), PortRef(p, "to_port"));
                case "delete_node": return DeleteNode(Str(p, "node"));
                case "set_node_property": return SetNodeProperty(Str(p, "node"), Str(p, "property"), p.GetProperty("value"));
                case "run_python": return await RunPython(Str(p, "code"), IntOpt(p, "timeout_sec", 120), IntOpt(p, "max_items", 100));
                default: throw new InvalidOperationException("unknown method: " + method);
            }
        }

        // ------------------------------------------------------------------ status / files

        private object Status()
        {
            var ws = Ws;
            var hw = ws as HomeWorkspaceModel;
            return new Dictionary<string, object>
            {
                ["dynamoVersion"] = DynamoModel.Version?.ToString(),
                ["host"] = _model.HostVersion,
                ["workspace"] = ws?.Name,
                ["file"] = ws?.FileName,
                ["isHomeWorkspace"] = hw != null,
                ["runType"] = hw?.RunSettings?.RunType.ToString(),
                ["hasUnsavedChanges"] = ws?.HasUnsavedChanges,
                ["nodeCount"] = ws?.Nodes.Count(),
                ["connectorCount"] = ws?.Connectors.Count(),
                ["pythonEnabled"] = _cfg.AllowPython,
            };
        }

        private object OpenGraph(string path)
        {
            if (!_cfg.AllowFileAccess) throw new InvalidOperationException("file access disabled in config.json");
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new FileNotFoundException("graph not found: " + path);
            if (!path.EndsWith(".dyn", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("only .dyn graphs can be opened");
            _model.OpenFileFromPath(path, false);
            return Status();
        }

        private object NewGraph(bool discardChanges)
        {
            if (Ws != null && Ws.HasUnsavedChanges && !discardChanges)
                throw new InvalidOperationException("the current graph has unsaved changes; call save_graph first or pass discard_changes=true");
            if (discardChanges) _model.ClearCurrentWorkspace();
            _vm.NewHomeWorkspaceCommand.Execute(null);
            return Status();
        }

        private object SaveGraph(string path)
        {
            if (!_cfg.AllowFileAccess) throw new InvalidOperationException("file access disabled in config.json");
            if (string.IsNullOrEmpty(path))
            {
                if (string.IsNullOrEmpty(Ws.FileName)) throw new InvalidOperationException("graph has no file yet; pass a path");
                path = Ws.FileName;
            }
            path = Path.GetFullPath(path);
            if (!path.EndsWith(".dyn", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("path must end in .dyn");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            Ws.Save(path);
            return new Dictionary<string, object> { ["saved"] = path };
        }

        // ------------------------------------------------------------------ graph inspection

        private object GetGraph(int maxItems, bool includeValues)
        {
            var ws = Ws;
            var nodes = ws.Nodes.Select(n => NodeInfo(n, maxItems, includeValues)).ToList();
            var conns = ws.Connectors.Select(c => new Dictionary<string, object>
            {
                ["from"] = $"{c.Start.Owner.Name}[{c.Start.Index}] ({c.Start.Owner.GUID})",
                ["to"] = $"{c.End.Owner.Name}[{c.End.Index}] ({c.End.Owner.GUID})",
                ["fromNode"] = c.Start.Owner.GUID.ToString(),
                ["fromPort"] = c.Start.Index,
                ["toNode"] = c.End.Owner.GUID.ToString(),
                ["toPort"] = c.End.Index,
            }).ToList();
            return new Dictionary<string, object> { ["status"] = Status(), ["nodes"] = nodes, ["connections"] = conns };
        }

        private object ListInputs()
        {
            return Ws.Nodes.Where(n => n.IsSetAsInput)
                .Select(n => new Dictionary<string, object>
                {
                    ["id"] = n.GUID.ToString(),
                    ["name"] = n.Name,
                    ["type"] = n.GetType().Name,
                    ["value"] = ReadProp(n, "Value"),
                }).ToList();
        }

        private Dictionary<string, object> NodeInfo(NodeModel n, int maxItems, bool includeValue)
        {
            var d = new Dictionary<string, object>
            {
                ["id"] = n.GUID.ToString(),
                ["name"] = n.Name,
                ["nickname"] = n.Name,
                ["type"] = n.GetType().Name,
                ["state"] = n.State.ToString(),
                ["isInput"] = n.IsSetAsInput,
                ["isOutput"] = n.IsSetAsOutput,
                ["frozen"] = n.IsFrozen,
                ["inPorts"] = n.InPorts.Select(p => p.Name).ToList(),
                ["outPorts"] = n.OutPorts.Select(p => p.Name).ToList(),
            };
            foreach (var prop in new[] { "Value", "Code", "Script" })
            {
                var v = ReadProp(n, prop);
                if (v != null) { d[prop.ToLowerInvariant()] = v; }
            }
            if (n.State == ElementState.Warning || n.State == ElementState.Error || n.State == ElementState.PersistentWarning)
                d["message"] = Msg(n);
            if (includeValue)
            {
                try { d["output"] = Convert(n.CachedValue, 3, maxItems); } catch (Exception e) { d["output"] = "<unreadable: " + e.Message + ">"; }
            }
            return d;
        }

        private object GetNodeValue(string node, int maxItems)
        {
            var n = FindNode(node);
            return new Dictionary<string, object> { ["node"] = NodeInfo(n, maxItems, true) };
        }

        private object GetOutputs(int maxItems, string node)
        {
            IEnumerable<NodeModel> nodes = node != null ? new[] { FindNode(node) } : Ws.Nodes.Where(n => n.IsSetAsOutput);
            var list = nodes.ToList();
            if (list.Count == 0)
                throw new InvalidOperationException("no nodes are marked 'Is Output'; right-click a node > 'Is Output', or pass node=<name or id>");
            return list.Select(n => new Dictionary<string, object>
            {
                ["id"] = n.GUID.ToString(),
                ["name"] = n.Name,
                ["state"] = n.State.ToString(),
                ["message"] = n.State == ElementState.Active ? null : Msg(n),
                ["value"] = Convert(n.CachedValue, 4, maxItems),
            }).ToList();
        }

        // ------------------------------------------------------------------ editing

        private object SetInput(string node, JsonElement value)
        {
            var n = FindNode(node);
            SetNodeValue(n, "Value", value);
            return new Dictionary<string, object> { ["node"] = n.Name, ["value"] = ReadProp(n, "Value") };
        }

        private object SetNodeProperty(string node, string property, JsonElement value)
        {
            var n = FindNode(node);
            if (property.Equals("NickName", StringComparison.OrdinalIgnoreCase)) { n.Name = value.GetString(); return NodeInfo(n, 5, false); }
            SetNodeValue(n, property, value);
            return NodeInfo(n, 5, false);
        }

        private void SetNodeValue(NodeModel n, string property, JsonElement value)
        {
            string s = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetDouble().ToString("R", CultureInfo.InvariantCulture),
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                _ => throw new InvalidOperationException("value must be a string, number or boolean (use a Code Block node for lists)")
            };
            _model.ExecuteCommand(new DynamoModel.UpdateModelValueCommand(Guid.Empty, n.GUID, property, s));
            // Some node types (e.g. Python) only take script text via the public property setter.
            var cur = ReadProp(n, property);
            if (!string.Equals(cur, s, StringComparison.Ordinal))
            {
                var pi = n.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
                if (pi != null && pi.CanWrite && pi.PropertyType == typeof(string)) pi.SetValue(n, s);
            }
        }

        private object SearchNodes(string query, int limit)
        {
            var tokens = query.ToLowerInvariant().Split(new[] { ' ', '.' }, StringSplitOptions.RemoveEmptyEntries);
            var hits = new List<(int score, Dictionary<string, object> row)>();
            foreach (var e in _model.SearchModel.Entries)
            {
                var name = (e.Name ?? "").ToLowerInvariant();
                var full = (e.FullName ?? "").ToLowerInvariant();
                var cat = (e.FullCategoryName ?? "").ToLowerInvariant();
                var desc = (e.Description ?? "").ToLowerInvariant();
                int score = 0; bool all = true;
                foreach (var t in tokens)
                {
                    if (name == t) score += 10; else if (name.Contains(t)) score += 5;
                    else if (full.Contains(t) || cat.Contains(t)) score += 3;
                    else if (desc.Contains(t)) score += 1;
                    else { all = false; break; }
                }
                if (!all) continue;
                hits.Add((score, new Dictionary<string, object>
                {
                    ["name"] = e.Name,
                    ["fullName"] = e.FullName,
                    ["category"] = e.FullCategoryName,
                    ["creationName"] = e.CreationName,
                    ["description"] = e.Description,
                    ["parameters"] = e.Parameters,
                }));
            }
            return hits.OrderByDescending(h => h.score).Take(limit).Select(h => h.row).ToList();
        }

        private object CreateNode(string creationName, double x, double y)
        {
            if (double.IsNaN(x)) x = 100 + (Ws.Nodes.Count() % 6) * 260;
            if (double.IsNaN(y)) y = 100 + (Ws.Nodes.Count() / 6) * 160;
            var id = Guid.NewGuid();
            _model.ExecuteCommand(new DynamoModel.CreateNodeCommand(id.ToString(), creationName, x, y, false, false));
            var n = Ws.Nodes.FirstOrDefault(m => m.GUID == id)
                ?? throw new InvalidOperationException("Dynamo did not create a node for creation_name '" + creationName + "'. Use search_nodes and pass the creationName it returns.");
            return NodeInfo(n, 5, false);
        }

        private object Connect(string fromNode, object fromPort, string toNode, object toPort)
        {
            var a = FindNode(fromNode); var b = FindNode(toNode);
            int ai = ResolvePort(a.OutPorts, fromPort, a.Name, "output");
            int bi = ResolvePort(b.InPorts, toPort, b.Name, "input");
            _model.ExecuteCommand(new DynamoModel.MakeConnectionCommand(a.GUID, ai, PortType.Output, DynamoModel.MakeConnectionCommand.Mode.Begin));
            _model.ExecuteCommand(new DynamoModel.MakeConnectionCommand(b.GUID, bi, PortType.Input, DynamoModel.MakeConnectionCommand.Mode.End));
            return new Dictionary<string, object> { ["connected"] = $"{a.Name}[{ai}] -> {b.Name}[{bi}]" };
        }

        private object DeleteNode(string node)
        {
            var n = FindNode(node);
            _model.ExecuteCommand(new DynamoModel.DeleteModelCommand(n.GUID));
            return new Dictionary<string, object> { ["deleted"] = n.Name };
        }

        // ------------------------------------------------------------------ execution

        private async Task<object> Run(int timeoutSec, int maxItems, bool forceAll)
        {
            var hw = Ws as HomeWorkspaceModel
                ?? throw new InvalidOperationException("current workspace is a custom node; open the home workspace first");
            var ok = await RunWorkspace(hw, timeoutSec, forceAll);
            var problems = Ws.Nodes.Where(n => n.State == ElementState.Warning || n.State == ElementState.Error || n.State == ElementState.PersistentWarning)
                .Select(n => new Dictionary<string, object> { ["node"] = n.Name, ["id"] = n.GUID.ToString(), ["state"] = n.State.ToString(), ["message"] = Msg(n) }).ToList();
            var res = new Dictionary<string, object> { ["completed"] = ok.completed, ["succeeded"] = ok.succeeded, ["problems"] = problems };
            if (Ws.Nodes.Any(n => n.IsSetAsOutput)) res["outputs"] = GetOutputs(maxItems, null);
            return res;
        }

        private static async Task<(bool completed, bool succeeded)> RunWorkspace(HomeWorkspaceModel hw, int timeoutSec, bool forceAll)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<EvaluationCompletedEventArgs> h = (s, e) => tcs.TrySetResult(e.EvaluationSucceeded);
            hw.EvaluationCompleted += h;
            try
            {
                if (forceAll) foreach (var n in hw.Nodes) n.MarkNodeAsModified(true);
                hw.Run();
                var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSec)));
                return done == tcs.Task ? (true, tcs.Task.Result) : (false, false);
            }
            finally { hw.EvaluationCompleted -= h; }
        }

        private async Task<object> RunPython(string code, int timeoutSec, int maxItems)
        {
            if (!_cfg.AllowPython) throw new InvalidOperationException("run_python is disabled (AllowPython=false in %LOCALAPPDATA%\\DynamoMcpBridge\\config.json)");
            var hw = Ws as HomeWorkspaceModel ?? throw new InvalidOperationException("open a home workspace first");

            var entry = _model.SearchModel.Entries
                .Where(e => string.Equals(e.Name, "Python Script", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Length).FirstOrDefault()
                ?? throw new InvalidOperationException("could not find the 'Python Script' node in the library");

            var id = Guid.NewGuid();
            _model.ExecuteCommand(new DynamoModel.CreateNodeCommand(id.ToString(), entry.CreationName, -400, -400, false, false));
            var node = Ws.Nodes.FirstOrDefault(m => m.GUID == id) ?? throw new InvalidOperationException("could not create Python node");
            try
            {
                // Dynamo's Python node returns whatever is assigned to OUT.
                SetNodeValue(node, "Script", JsonDocument.Parse(JsonSerializer.Serialize(code)).RootElement);
                var r = await RunWorkspace(hw, timeoutSec, false);
                var res = new Dictionary<string, object>
                {
                    ["completed"] = r.completed,
                    ["state"] = node.State.ToString(),
                    ["message"] = node.State == ElementState.Active ? null : Msg(node),
                    ["result"] = Convert(node.CachedValue, 5, maxItems),
                };
                return res;
            }
            finally { _model.ExecuteCommand(new DynamoModel.DeleteModelCommand(id)); }
        }

        // ------------------------------------------------------------------ utilities

        private NodeModel FindNode(string key)
        {
            var nodes = Ws.Nodes.ToList();
            if (Guid.TryParse(key, out var g)) { var byId = nodes.FirstOrDefault(n => n.GUID == g); if (byId != null) return byId; }
            var exact = nodes.Where(n => string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 0) exact = nodes.Where(n => string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0];
            if (exact.Count > 1) throw new InvalidOperationException($"'{key}' matches {exact.Count} nodes; use an id: " + string.Join(", ", exact.Select(n => n.GUID)));
            throw new InvalidOperationException($"no node named or identified '{key}'");
        }

        private static int ResolvePort(IEnumerable<PortModel> ports, object port, string nodeName, string kind)
        {
            var list = ports.ToList();
            if (port is int i) { if (i < 0 || i >= list.Count) throw new InvalidOperationException($"{kind} port {i} out of range on '{nodeName}' (has {list.Count})"); return i; }
            var name = (string)port;
            var m = list.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (m.Count == 1) return m[0].Index;
            throw new InvalidOperationException($"{kind} port '{name}' not found on '{nodeName}'. Ports: " + string.Join(", ", list.Select(p => $"{p.Index}:{p.Name}")));
        }

        private static string Msg(NodeModel n)
            => string.Join("; ", n.NodeInfos.Select(i => i.Message).Where(m => !string.IsNullOrWhiteSpace(m)));

        private static string ReadProp(NodeModel n, string name)
        {
            try
            {
                var pi = n.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (pi == null) return null;
                var v = pi.GetValue(n);
                return v == null ? null : System.Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        private static object Convert(MirrorData d, int depth, int maxItems)
        {
            if (d == null) return null;
            try
            {
                if (d.IsNull) return null;
                if (d.IsCollection)
                {
                    var items = d.GetElements();
                    var list = new List<object>();
                    int count = 0;
                    foreach (var e in items)
                    {
                        if (count++ >= maxItems) { list.Add($"... ({items.Count()} items total)"); break; }
                        list.Add(depth <= 0 ? "..." : Convert(e, depth - 1, maxItems));
                    }
                    return list;
                }
                var data = d.Data;
                switch (data)
                {
                    case bool _: case string _: case int _: case long _: return data;
                    case double dv: return double.IsFinite(dv) ? dv : (object)dv.ToString(CultureInfo.InvariantCulture);
                    case float fv: return float.IsFinite(fv) ? fv : (object)fv.ToString(CultureInfo.InvariantCulture);
                }
                return new Dictionary<string, object>
                {
                    ["type"] = d.Class?.ClassName ?? data?.GetType().Name,
                    ["str"] = d.StringData ?? data?.ToString(),
                };
            }
            catch (Exception e) { return "<unreadable: " + e.Message + ">"; }
        }

        // JSON param helpers
        private static string Str(JsonElement p, string k) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : throw new ArgumentException("missing string parameter '" + k + "'");
        private static string StrOpt(JsonElement p, string k) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        private static int IntOpt(JsonElement p, string k, int d) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : d;
        private static double DblOpt(JsonElement p, string k, double d) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : d;
        private static bool BoolOpt(JsonElement p, string k, bool d) => p.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : d;
        private static object PortRef(JsonElement p, string k)
        {
            if (!p.TryGetProperty(k, out var v)) return 0;
            return v.ValueKind == JsonValueKind.Number ? (object)v.GetInt32() : v.GetString();
        }
    }
}
