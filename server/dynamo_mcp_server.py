"""MCP server for Dynamo.

Talks to the DynamoMcpBridge view extension running inside Dynamo (Advance Steel, Revit,
Civil 3D, Sandbox...). Run with:  uv run --with "mcp<2" dynamo_mcp_server.py
Env: DYNAMO_MCP_PID selects a specific Dynamo process when several are open.
"""
from __future__ import annotations

import glob
import json
import os
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

from mcp.server.fastmcp import FastMCP

mcp = FastMCP("dynamo")

BRIDGE_DIR = Path(os.environ.get("LOCALAPPDATA", str(Path.home()))) / "DynamoMcpBridge"


class BridgeError(RuntimeError):
    pass


def _discover() -> dict:
    """Find a live bridge: newest discovery file whose endpoint answers /health."""
    want = os.environ.get("DYNAMO_MCP_PID")
    files = sorted(glob.glob(str(BRIDGE_DIR / "bridge-*.json")), key=os.path.getmtime, reverse=True)
    for f in files:
        try:
            info = json.loads(Path(f).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if want and str(info.get("pid")) != want:
            continue
        try:
            req = urllib.request.Request(f"http://127.0.0.1:{info['port']}/health")
            with urllib.request.urlopen(req, timeout=2) as r:
                if json.load(r).get("ok"):
                    return info
        except (urllib.error.URLError, OSError, ValueError):
            continue
    raise BridgeError(
        "No running Dynamo bridge found. Open Dynamo (the DynamoMcpBridge package must be "
        "installed - run install.ps1 and restart Dynamo)."
    )


def call(method: str, timeout: float = 30, **params: Any) -> Any:
    info = _discover()
    body = json.dumps({"method": method, "params": {k: v for k, v in params.items() if v is not None}}).encode()
    req = urllib.request.Request(
        f"http://127.0.0.1:{info['port']}/rpc",
        data=body,
        headers={"Authorization": f"Bearer {info['token']}", "Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            payload = json.load(r)
    except urllib.error.HTTPError as e:
        raise BridgeError(f"bridge returned HTTP {e.code}") from e
    except (urllib.error.URLError, TimeoutError, OSError) as e:
        raise BridgeError(f"bridge unreachable or timed out: {e}") from e
    if not payload.get("ok"):
        raise BridgeError(payload.get("error", "unknown bridge error"))
    return payload["result"]


# ------------------------------------------------------------------ session / files

@mcp.tool()
def dynamo_status() -> Any:
    """Show the connected Dynamo session: version, host, open graph, run mode, node count."""
    return call("status")


@mcp.tool()
def dynamo_list_graphs(folder: str, recursive: bool = True) -> list[str]:
    """List .dyn graph files in a folder, so you can pick one to open or run."""
    root = Path(folder).expanduser()
    if not root.is_dir():
        raise BridgeError(f"not a folder: {root}")
    pattern = "**/*.dyn" if recursive else "*.dyn"
    return sorted(str(p) for p in root.glob(pattern))[:500]


@mcp.tool()
def dynamo_open_graph(path: str) -> Any:
    """Open a .dyn graph in Dynamo and make it the current workspace."""
    return call("open_graph", path=path)


@mcp.tool()
def dynamo_new_graph(discard_changes: bool = False) -> Any:
    """Start a new empty graph. Refuses if the current graph has unsaved changes unless discard_changes=true."""
    return call("new_graph", discard_changes=discard_changes)


@mcp.tool()
def dynamo_save_graph(path: str | None = None) -> Any:
    """Save the current graph. Without a path, saves over its existing file."""
    return call("save_graph", path=path)


# ------------------------------------------------------------------ inspect

@mcp.tool()
def dynamo_get_graph(include_values: bool = True, max_items: int = 20) -> Any:
    """Describe the current graph: every node (id, name, type, state, ports, input value/code, cached output) and every connection."""
    return call("get_graph", include_values=include_values, max_items=max_items)


@mcp.tool()
def dynamo_list_inputs() -> Any:
    """List the nodes flagged 'Is Input' (the graph's parameters) with their current values."""
    return call("list_inputs")


@mcp.tool()
def dynamo_get_node_value(node: str, max_items: int = 100) -> Any:
    """Read one node's cached output. `node` is a node id (GUID) or its name."""
    return call("get_node_value", node=node, max_items=max_items)


# ------------------------------------------------------------------ run

@mcp.tool()
def dynamo_set_input(node: str, value: str | float | bool) -> Any:
    """Set an input node's value (number slider, integer, string, boolean...). `node` is an id or name."""
    return call("set_input", node=node, value=value)


@mcp.tool()
def dynamo_run(timeout_sec: int = 300, max_items: int = 50) -> Any:
    """Force the whole current graph to re-execute and wait for it. Returns warnings/errors per node, plus outputs of nodes flagged 'Is Output'."""
    return call("run", timeout=timeout_sec + 30, timeout_sec=timeout_sec, max_items=max_items)


@mcp.tool()
def dynamo_run_graph_file(
    path: str,
    inputs: dict[str, str | float | bool] | None = None,
    timeout_sec: int = 300,
    max_items: int = 50,
) -> Any:
    """One-shot: open a .dyn, set inputs by node name, run, and return the 'Is Output' values.
    This is the way to use an existing graph as a tool. Inputs must be flagged 'Is Input' in the graph."""
    call("open_graph", path=path)
    declared = {i["name"].lower(): i for i in call("list_inputs")}
    for name, value in (inputs or {}).items():
        if name.lower() not in declared:
            raise BridgeError(f"'{name}' is not an input of this graph. Inputs: {sorted(declared)}")
        call("set_input", node=declared[name.lower()]["id"], value=value)
    return call("run", timeout=timeout_sec + 30, timeout_sec=timeout_sec, max_items=max_items)


@mcp.tool()
def dynamo_get_outputs(node: str | None = None, max_items: int = 50) -> Any:
    """Read the cached values of nodes flagged 'Is Output' (or one named node) without re-running."""
    return call("get_outputs", node=node, max_items=max_items)


# ------------------------------------------------------------------ build graphs

@mcp.tool()
def dynamo_search_nodes(query: str, limit: int = 15) -> Any:
    """Search the node library (including Advance Steel nodes). Returns creationName values to pass to dynamo_create_node."""
    return call("search_nodes", query=query, limit=limit)


@mcp.tool()
def dynamo_create_node(creation_name: str, x: float | None = None, y: float | None = None) -> Any:
    """Add a node to the current graph using a creationName from dynamo_search_nodes (or 'Code Block')."""
    return call("create_node", creation_name=creation_name, x=x, y=y)


@mcp.tool()
def dynamo_set_node_property(node: str, property: str, value: str | float | bool) -> Any:
    """Set a node property: 'Value' (inputs), 'Code' (Code Block), 'Script' (Python), or 'NickName' (rename)."""
    return call("set_node_property", node=node, property=property, value=value)


@mcp.tool()
def dynamo_connect(from_node: str, to_node: str, from_port: str | int = 0, to_port: str | int = 0) -> Any:
    """Wire an output port of one node to an input port of another. Ports are names or 0-based indexes."""
    return call("connect", from_node=from_node, from_port=from_port, to_node=to_node, to_port=to_port)


@mcp.tool()
def dynamo_delete_node(node: str) -> Any:
    """Delete a node (and its connections) from the current graph."""
    return call("delete_node", node=node)


@mcp.tool()
def dynamo_run_python(code: str, timeout_sec: int = 120, max_items: int = 100) -> Any:
    """Run Python inside Dynamo (CPython3 node, with access to the host app and Advance Steel APIs).
    Assign the value to return to the variable OUT. Executes with the permissions of the Dynamo process,
    so it can change the open drawing. Can be disabled with AllowPython=false in %LOCALAPPDATA%\\DynamoMcpBridge\\config.json."""
    return call("run_python", timeout=timeout_sec + 30, code=code, timeout_sec=timeout_sec, max_items=max_items)


if __name__ == "__main__":
    mcp.run()
