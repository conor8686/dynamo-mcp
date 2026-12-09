# dynamo-mcp

An MCP server that lets Claude (or any MCP client) drive a **running Dynamo session** - built for
Dynamo for Advance Steel 2027 (Dynamo 4.0 / .NET 10), but it only uses DynamoCore APIs so it also
works in Dynamo for Revit / Civil 3D / Sandbox.

```
MCP client --stdio--> server/dynamo_mcp_server.py --HTTP 127.0.0.1 + bearer token--> bridge (inside Dynamo)
```

* `bridge/` - C# Dynamo **view extension**. Starts a loopback-only JSON-RPC endpoint when Dynamo loads and
  runs every operation on Dynamo's UI thread. Writes `%LOCALAPPDATA%\DynamoMcpBridge\bridge-<pid>.json`
  (port + random token) so the server can find it. Rejects non-loopback Host, any `Origin` header, and
  requests without the token.
* `server/dynamo_mcp_server.py` - the MCP server (FastMCP, `mcp<2`).
* `package/` - Dynamo package manifest + view-extension definition.

## Install

```powershell
.\install.ps1          # builds the bridge and installs it as a Dynamo package; then restart Dynamo
```
Other host: `.\install.ps1 -DynamoCore "<...\Core>" -UserDataDir "$env:APPDATA\Dynamo\Dynamo Revit\4.0"`.

Register the server with your MCP client, e.g. Claude Code:

```powershell
claude mcp add dynamo -- uv run --with "mcp<2" <full path>\server\dynamo_mcp_server.py
```

## Tools

| Tool | What it does |
|---|---|
| `dynamo_status` | Version, host, open graph, run mode |
| `dynamo_list_graphs` / `open_graph` / `new_graph` / `save_graph` | File handling |
| `dynamo_get_graph` / `list_inputs` / `get_node_value` / `get_outputs` | Inspect nodes, connections, cached values |
| `dynamo_set_input` / `run` | Change an input, force re-execution, get warnings and outputs |
| `dynamo_run_graph_file` | One shot: open a `.dyn`, set inputs, run, return outputs - turns a graph into a tool |
| `dynamo_search_nodes` / `create_node` / `connect` / `set_node_property` / `delete_node` | Build graphs (including Advance Steel nodes) |
| `dynamo_run_python` | Run Python in Dynamo via a temporary Python Script node |

Flag the graph's parameters with **Is Input** and results with **Is Output** (right-click a node) so
`list_inputs` / `run_graph_file` can see them.

## Safety

`%LOCALAPPDATA%\DynamoMcpBridge\config.json` is created on first start:
`AllowPython` (default `true`) gates `dynamo_run_python`; `AllowFileAccess` gates open/save. The endpoint
is reachable only from this machine and needs the token, but anything running as your user can read that
token - treat it like your own session. `run_python` can modify the open drawing.

## Status

Compiles against Dynamo 4.0.0.3277. Not yet exercised against a live Dynamo session; see the commit history.

## License

MIT - see [LICENSE](LICENSE).
