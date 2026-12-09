using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;
using Dynamo.Models;
using Dynamo.ViewModels;
using Dynamo.Wpf.Extensions;

namespace DynamoMcpBridge
{
    /// <summary>
    /// Dynamo view extension that hosts a loopback-only JSON-RPC endpoint inside the Dynamo process,
    /// so an external MCP server can open, edit, run and read Dynamo graphs. Works in any host
    /// (Dynamo for Advance Steel, Revit, Civil 3D, Sandbox) because it only uses DynamoCore APIs.
    /// </summary>
    public class BridgeViewExtension : IViewExtension
    {
        public string UniqueId => "5E2B7C1A-3D4F-4A86-9C0E-D17A4C8B6F21";
        public string Name => "Dynamo MCP Bridge";

        private HttpListener _listener;
        private string _token;
        private string _discoveryFile;
        private int _port;
        private DynamoOps _ops;
        private Dispatcher _dispatcher;
        private BridgeConfig _config;

        public void Startup(ViewStartupParams p) { }

        public void Loaded(ViewLoadedParams p)
        {
            try
            {
                var vm = p.DynamoWindow.DataContext as DynamoViewModel;
                if (vm == null) return;

                _dispatcher = p.DynamoWindow.Dispatcher;
                _config = BridgeConfig.LoadOrCreate();
                _ops = new DynamoOps(vm, _config);
                _token = NewToken();

                StartListener();
                WriteDiscoveryFile(vm);
                vm.Model.Logger.Log($"[MCP Bridge] listening on 127.0.0.1:{_port}");
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(Path.Combine(BridgeConfig.Dir, "bridge-error.log"), DateTime.Now + " " + ex + Environment.NewLine); } catch { }
            }
        }

        public void Shutdown()
        {
            try { _listener?.Stop(); _listener?.Close(); } catch { }
            try { if (_discoveryFile != null && File.Exists(_discoveryFile)) File.Delete(_discoveryFile); } catch { }
        }

        public void Dispose() { Shutdown(); }

        // ---------------------------------------------------------------- listener

        private void StartListener()
        {
            for (int port = 47821; port < 47871; port++)
            {
                var l = new HttpListener();
                l.Prefixes.Add($"http://127.0.0.1:{port}/");
                try { l.Start(); _listener = l; _port = port; break; }
                catch (HttpListenerException) { l.Close(); }
            }
            if (_listener == null) throw new InvalidOperationException("No free port in 47821-47870");

            Task.Run(async () =>
            {
                while (_listener != null && _listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                    catch { break; }
                    _ = Task.Run(() => HandleAsync(ctx));
                }
            });
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request; var res = ctx.Response;
            try
            {
                // Defence against browser/DNS-rebinding attacks: loopback Host only, no Origin, bearer token.
                var host = req.Headers["Host"] ?? "";
                if (req.Headers["Origin"] != null || !(host == $"127.0.0.1:{_port}" || host == $"localhost:{_port}"))
                { await Write(res, 403, Err("forbidden")); return; }

                if (req.Url.AbsolutePath == "/health" && req.HttpMethod == "GET")
                { await Write(res, 200, Ok(new Dictionary<string, object> { ["pid"] = Environment.ProcessId })); return; }

                var auth = req.Headers["Authorization"] ?? "";
                if (!FixedTimeEquals(auth, "Bearer " + _token)) { await Write(res, 401, Err("unauthorized")); return; }
                if (req.Url.AbsolutePath != "/rpc" || req.HttpMethod != "POST") { await Write(res, 404, Err("not found")); return; }

                string body;
                using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = await sr.ReadToEndAsync().ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var method = root.GetProperty("method").GetString();
                var prm = root.TryGetProperty("params", out var pe) ? pe.Clone() : JsonDocument.Parse("{}").RootElement.Clone();

                object result;
                try
                {
                    var op = _dispatcher.InvokeAsync(() => _ops.Invoke(method, prm));
                    result = await (await op.Task).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await Write(res, 200, Err(ex.InnerException?.Message ?? ex.Message)); return;
                }
                await Write(res, 200, Ok(result));
            }
            catch (Exception ex)
            {
                try { await Write(res, 400, Err(ex.Message)); } catch { }
            }
        }

        // ---------------------------------------------------------------- helpers

        private static string Ok(object r) => JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["result"] = r });
        private static string Err(string m) => JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = m });

        private static async Task Write(HttpListenerResponse res, int status, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            res.Close();
        }

        private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        private static bool FixedTimeEquals(string a, string b)
            => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

        private void WriteDiscoveryFile(DynamoViewModel vm)
        {
            Directory.CreateDirectory(BridgeConfig.Dir);
            _discoveryFile = Path.Combine(BridgeConfig.Dir, $"bridge-{Environment.ProcessId}.json");
            var info = new Dictionary<string, object>
            {
                ["pid"] = Environment.ProcessId,
                ["port"] = _port,
                ["token"] = _token,
                ["process"] = Process.GetCurrentProcess().ProcessName,
                ["dynamoVersion"] = DynamoModel.Version,
                ["started"] = DateTime.UtcNow.ToString("o"),
            };
            File.WriteAllText(_discoveryFile, JsonSerializer.Serialize(info));
        }
    }

    public class BridgeConfig
    {
        public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamoMcpBridge");
        public static string FilePath => Path.Combine(Dir, "config.json");

        /// <summary>Allow the run_python tool (runs arbitrary Python inside Dynamo via a temporary Python Script node).</summary>
        public bool AllowPython { get; set; } = true;
        /// <summary>Allow open_graph / save_graph to touch the file system.</summary>
        public bool AllowFileAccess { get; set; } = true;

        public static BridgeConfig LoadOrCreate()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<BridgeConfig>(File.ReadAllText(FilePath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new BridgeConfig();
                var c = new BridgeConfig();
                File.WriteAllText(FilePath, JsonSerializer.Serialize(c, new JsonSerializerOptions { WriteIndented = true }));
                return c;
            }
            catch { return new BridgeConfig(); }
        }
    }
}
