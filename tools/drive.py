#!/usr/bin/env python3
# Walks the MCP surface over stdio: status -> launch -> open -> recalc -> ... -> quit.
# usage: MATHCAD_MCP=/path/to/bin/mathcad-mcp python3 tools/drive.py
# (Mathcad may be running or not; the script launches it if needed)
import json, os, queue, subprocess, sys, threading, time

# launcher on PATH, or point MATHCAD_MCP at it
CMD = [os.environ.get("MATHCAD_MCP", "mathcad-mcp")]

proc = subprocess.Popen(CMD, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                        stderr=open("/tmp/mcp-drive.err", "w"), text=True, bufsize=1)
q = queue.Queue()

def reader():
    for line in proc.stdout:
        q.put(line)
threading.Thread(target=reader, daemon=True).start()

next_id = 0
def call(method, params=None, timeout=180):
    global next_id
    next_id += 1
    msg = {"jsonrpc": "2.0", "id": next_id, "method": method}
    if params is not None:
        msg["params"] = params
    proc.stdin.write(json.dumps(msg) + "\n")
    proc.stdin.flush()
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            line = q.get(timeout=max(0.1, deadline - time.time()))
        except queue.Empty:
            break
        line = line.strip()
        if not line:
            continue
        try:
            obj = json.loads(line)
        except Exception:
            print("NON-JSON:", line[:200])
            continue
        if obj.get("id") == next_id:
            return obj
        print("  (stray)", json.dumps(obj)[:200])
    raise TimeoutError(f"no response to {method} within {timeout}s")

def tool(name, args=None, timeout=180):
    r = call("tools/call", {"name": name, "arguments": args or {}}, timeout)
    if "error" in r:
        return {"RPC_ERROR": r["error"]}
    res = r.get("result", {})
    text = "".join(c.get("text", "") for c in res.get("content", []) if c.get("type") == "text")
    out = {"isError": res.get("isError", False), "text": text}
    try:
        out["json"] = json.loads(text)
    except Exception:
        pass
    return out

def show(label, res):
    text = res.get('text', res)
    print(f"[{label}] isError={res.get('isError')} {str(text)[:600]}")

show("initialize", call("initialize", {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "drv", "version": "1"}}))
proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")
proc.stdin.flush()

show("status(before)", tool("mathcad_status"))
t0 = time.time()
show("launch", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
print(f"  launch took {time.time()-t0:.1f}s")
show("status(after)", tool("mathcad_status"))
show("list", tool("mathcad_list_worksheets"))
t0 = time.time()
opened = tool("mathcad_open", {"path": "/tmp/mcp-test/test.mcdx"})
show("open /tmp/mcp-test/test.mcdx", opened)
print(f"  open took {time.time()-t0:.1f}s")
idx = opened.get("json", {}).get("index", 1)
show("list2", tool("mathcad_list_worksheets"))
show("recalculate", tool("mathcad_recalculate", {"index": idx}))
show("inputs", tool("mathcad_inputs", {"index": idx}))
show("outputs", tool("mathcad_outputs", {"index": idx}))
show("set_value missing alias", tool("mathcad_set_value", {"index": idx, "alias": "x", "value": 3}))
show("get_value missing alias", tool("mathcad_get_value", {"index": idx, "alias": "x"}))
show("save_as", tool("mathcad_save_as", {"index": idx, "path": "/tmp/mcp-test/out.mcdx"}))
show("close", tool("mathcad_close", {"index": idx, "save": "discard"}))
show("list3", tool("mathcad_list_worksheets"))
show("quit", tool("mathcad_quit", {"save": "discard"}))
time.sleep(1)
show("status(after quit)", tool("mathcad_status"))
time.sleep(2)
show("status(final)", tool("mathcad_status"))

proc.stdin.close()
try:
    proc.wait(timeout=10)
except Exception:
    proc.kill()
print("driver done")
