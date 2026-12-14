#!/usr/bin/env python3
# Walks the MCP surface over stdio: direct mcdx readers, then status -> launch
# -> open -> recalc -> set/get/matrix/batch -> events -> visible -> open_ex
# -> save_as -> close -> quit, then a stale-RCW recovery check.
# usage: MATHCAD_MCP=/path/to/launcher python3 tools/drive.py
# (Mathcad may be running or not; the script launches it if needed)
import json, os, queue, shutil, subprocess, sys, threading, time

# launcher on PATH, or point MATHCAD_MCP at it
CMD = [os.environ.get("MATHCAD_MCP", "mathcad-mcp")]
# point this at any small .mcdx you can copy around
TEST_SRC = os.environ.get("MATHCAD_TEST_MCDX", "/tmp/mcp-test/test.mcdx")
if not os.path.exists(TEST_SRC):
    sys.exit("missing " + TEST_SRC)

drive_copy = "/tmp/mcp-test/drive-copy.mcdx"
drive_ex = "/tmp/mcp-test/drive-ex.mcdx"
drive_out = "/tmp/mcp-test/drive-out.mcdx"
shutil.copyfile(TEST_SRC, drive_copy)
shutil.copyfile(TEST_SRC, drive_ex)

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

failures = []
def check(label, cond, detail=""):
    if cond:
        print(f"PASS {label}")
    else:
        failures.append(label)
        print(f"FAIL {label} {detail}")

def show(label, res):
    text = res.get('text', res)
    print(f"[{label}] isError={res.get('isError')} {str(text)[:500]}")
    return res

def j(res):
    return res.get("json", {}) if isinstance(res, dict) else {}

init = call("initialize", {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "drv", "version": "1"}})
print("[initialize]", json.dumps(init)[:300])
proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}) + "\n")
proc.stdin.flush()

tools_resp = call("tools/list")
tool_names = [t["name"] for t in tools_resp.get("result", {}).get("tools", [])]
bad_schemas = []
for t in tools_resp.get("result", {}).get("tools", []):
    schema = t.get("inputSchema")
    try:
        if isinstance(schema, str):
            json.loads(schema)
    except Exception:
        bad_schemas.append(t["name"])
check("tools/list 39 tools", len(tool_names) == 39, str(len(tool_names)))
check("tools/list schemas valid", not bad_schemas, str(bad_schemas))
for required in ["mathcad_set_matrix", "mathcad_get_matrix", "mathcad_get_input_matrix",
                 "mathcad_get_value_as", "mathcad_get_matrix_as", "mathcad_set_values",
                 "mathcad_visible", "mathcad_active_worksheet", "mathcad_close_all",
                 "mathcad_open_ex", "mathcad_set_calculation_timeout",
                 "mathcad_subscribe_events", "mathcad_events_poll",
                 "mathcad_mcdx_info", "mathcad_mcdx_regions", "mathcad_mcdx_results"]:
    check("catalog has " + required, required in tool_names)
print("  tools:", ", ".join(tool_names))

# Direct .mcdx reader works with no Mathcad running.
st = show("status(before)", tool("mathcad_status"))
check("status before launch not running", j(st).get("running") is False)

mi = show("mcdx_info", tool("mathcad_mcdx_info", {"path": drive_copy}))
check("mcdx_info entries", j(mi).get("entryCount", 0) > 0)
check("mcdx_info regions count", j(mi).get("regions", {}).get("count") == 15, str(j(mi).get("regions")))
check("mcdx_info results count", j(mi).get("results", {}).get("count") == 14, str(j(mi).get("results")))
check("mcdx_info has calculation", "calculation" in j(mi))

regions = show("mcdx_regions", tool("mathcad_mcdx_regions", {"path": drive_copy}))
rlist = j(regions).get("regions", [])
check("mcdx_regions count", j(regions).get("count") == 15, str(j(regions).get("count")))
check("mcdx_regions math rendered", any("T(t):=" in r.get("content", "") for r in rlist))
check("mcdx_regions text extracted", any(r.get("type") == "text" and "body temp" in r.get("content", "") for r in rlist))
check("mcdx_regions label extracted", any(r.get("label") == "t_max" for r in rlist))
check("mcdx_regions plot parsed", any(r.get("type") == "plot" and "xyPlot" in r.get("plotType", "") for r in rlist))

results = show("mcdx_results", tool("mathcad_mcdx_results", {"path": drive_copy}))
reslist = j(results).get("results", [])
check("mcdx_results count", j(results).get("count") == 14, str(j(results).get("count")))
check("mcdx_results has errors", any("errors" in r for r in reslist))
check("mcdx_results has trace", any("trace" in r for r in reslist))
check("mcdx_results has region refs", any(r.get("regions") for r in reslist))
missing = show("mcdx_info missing", tool("mathcad_mcdx_info", {"path": "/tmp/mcp-test/does-not-exist.mcdx"}))
check("mcdx_info missing is error", missing.get("isError") is True)

t0 = time.time()
launch_res = show("launch", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
print(f"  launch took {time.time()-t0:.1f}s")
check("launch ok", j(launch_res).get("ok") is True)
sa = show("status(after)", tool("mathcad_status"))
check("status after launch running", j(sa).get("running") is True)

sub = show("subscribe_events", tool("mathcad_subscribe_events", {"enabled": True}))
check("subscribe_events ok", j(sub).get("ok") is True and j(sub).get("return_code") == 0, str(sub))

t0 = time.time()
opened = show("open copy", tool("mathcad_open", {"path": drive_copy}))
print(f"  open took {time.time()-t0:.1f}s")
check("open copy ok", not opened.get("isError") and "index" in j(opened))
idx = j(opened).get("index", 1)
ws_name = j(opened).get("name", "")

l2 = show("list2", tool("mathcad_list_worksheets"))
check("list2 includes extras", isinstance(l2.get("json"), list) and len(l2["json"]) >= 2 and
      "workingDirectory" in l2["json"][0] and "tabName" in l2["json"][0])
inp = show("inputs by worksheet name", tool("mathcad_inputs", {"worksheet": ws_name}))
check("worksheet name addressing", not inp.get("isError") and j(inp).get("count") == 0)
act = show("activate by worksheet path", tool("mathcad_activate", {"worksheet": drive_copy}))
check("worksheet path addressing", j(act).get("ok") is True)
unk = show("unknown worksheet name", tool("mathcad_inputs", {"worksheet": "no-such-sheet"}))
check("unknown worksheet name is error", unk.get("isError") is True)
check("recalculate", j(show("recalculate", tool("mathcad_recalculate", {"index": idx}))).get("ok") is True)
check("inputs", j(show("inputs", tool("mathcad_inputs", {"index": idx}))).get("count") == 0)
check("outputs", j(show("outputs", tool("mathcad_outputs", {"index": idx}))).get("count") == 0)

show("set_title", tool("mathcad_set_title", {"worksheet": ws_name, "title": "drive test"}))
sv = show("set_value missing alias", tool("mathcad_set_value", {"index": idx, "alias": "x", "value": 3}))
check("set_value missing alias rc=1", j(sv).get("return_code") == 1)
gv = show("get_value missing alias", tool("mathcad_get_value", {"index": idx, "alias": "x"}))
check("get_value missing alias error_code=1", j(gv).get("error_code") == 1)

sm = show("set_matrix missing alias", tool("mathcad_set_matrix", {"index": idx, "alias": "x", "values": [[1, 2], [3, 4]], "units": ""}))
check("set_matrix missing alias rc=1", not sm.get("isError") and j(sm).get("return_code") == 1 and j(sm).get("rows") == 2)
gm = show("get_matrix missing alias", tool("mathcad_get_matrix", {"index": idx, "alias": "x"}))
check("get_matrix missing alias error_code=1", j(gm).get("error_code") == 1)
gim = show("get_input_matrix missing alias", tool("mathcad_get_input_matrix", {"index": idx, "alias": "x"}))
check("get_input_matrix missing alias error_code=1", j(gim).get("error_code") == 1)
gva = show("get_value_as missing alias", tool("mathcad_get_value_as", {"index": idx, "alias": "x", "units": "m"}))
check("get_value_as missing alias error_code=1", j(gva).get("error_code") == 1 and j(gva).get("units") == "m")
gma = show("get_matrix_as missing alias", tool("mathcad_get_matrix_as", {"index": idx, "alias": "x", "units": "m"}))
check("get_matrix_as missing alias error_code=1", j(gma).get("error_code") == 1 and j(gma).get("units") == "m")
batch = show("set_values missing aliases", tool("mathcad_set_values", {
    "index": idx,
    "timeout_seconds": 5,
    "items": [
        {"alias": "a", "type": "real", "value": 1.5, "units": "m"},
        {"alias": "b", "type": "string", "value": "hello"},
        {"alias": "c", "type": "sexpr", "value": "x+1"},
        {"alias": "d", "type": "matrix", "value": [[1, 2], [3, 4]], "units": ""},
    ]
}))
check("set_values batch results", j(batch).get("count") == 4 and
      all(r.get("return_code") == 1 for r in j(batch).get("results", [])), str(j(batch)))

vb = show("visible get", tool("mathcad_visible", {}))
check("visible get true", j(vb).get("visible") is True)
voff = show("visible false", tool("mathcad_visible", {"visible": False}))
check("visible false", j(voff).get("visible") is False)
von = show("visible true", tool("mathcad_visible", {"visible": True}))
check("visible true", j(von).get("visible") is True)
aw = show("active_worksheet", tool("mathcad_active_worksheet", {}))
check("active_worksheet info", j(aw).get("active") is True and j(aw).get("index") == idx, str(j(aw)))
ct = show("set_calculation_timeout", tool("mathcad_set_calculation_timeout", {"index": idx, "seconds": 60}))
check("set_calculation_timeout", j(ct).get("seconds") == 60, str(j(ct)))

oex = show("open_ex", tool("mathcad_open_ex", {
    "path": drive_ex,
    "options": {
        "FileLocationHistoryDisabled": True,
        "CaseInsensitiveAliasComparisonEnabled": True,
        "OperationsWithEnabledStateGeneration": 1,
        "RequestToUpdateInputsEnabled": True,
    }
}))
check("open_ex ok and options accepted", not oex.get("isError") and
      all(v == 0 for v in j(oex).get("optionResults", {}).values()) and
      len(j(oex).get("optionResults", {})) == 4, str(j(oex)))
show("list after open_ex", tool("mathcad_list_worksheets"))

save_as = show("save_as", tool("mathcad_save_as", {"index": idx, "path": drive_out}))
check("save_as ok", j(save_as).get("ok") is True and os.path.exists(drive_out))
events_poll = show("events poll (after mutation)", tool("mathcad_events_poll", {"max": 50}))
check("events poll non-empty", j(events_poll).get("count", 0) > 0 and
      {"OnWorksheetSaved", "OnWorksheetRenamed"} & {e.get("type") for e in j(events_poll).get("events", [])},
      str(j(events_poll)))
unsub = show("unsubscribe events", tool("mathcad_subscribe_events", {"enabled": False}))
check("unsubscribe events ok", j(unsub).get("ok") is True)

cls = show("close copy by path", tool("mathcad_close", {"worksheet": drive_out, "save": "discard"}))
check("close copy ok", j(cls).get("ok") is True)
ca = show("close_all", tool("mathcad_close_all", {"save": "discard"}))
check("close_all ok", j(ca).get("ok") is True)
show("list3", tool("mathcad_list_worksheets"))
qt = show("quit", tool("mathcad_quit", {"save": "discard"}))
check("quit ok", j(qt).get("ok") is True and j(qt).get("was_running") is True)
time.sleep(1)
st1 = show("status(after quit)", tool("mathcad_status"))
check("status after quit not running", j(st1).get("running") is False)
time.sleep(2)
st2 = show("status(final)", tool("mathcad_status"))
check("status final not running", j(st2).get("running") is False)

# Lifecycle: cache a COM app, close Mathcad gently from outside (same as the
# user closing the window), relaunch through the same server; the stale RCW
# must be dropped and recreated.
rl1 = show("relaunch for stale test", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
check("relaunch ok", j(rl1).get("ok") is True)
st_rl = show("status(relaunched)", tool("mathcad_status"))
check("relaunched status running", j(st_rl).get("running") is True and "com_error" not in j(st_rl), str(j(st_rl)))
closed_externally = False
if os.environ.get("DISPLAY") and shutil.which("xdotool"):
    out = subprocess.run(["xdotool", "search", "--onlyvisible", "--name", "Mathcad Prime"],
                         capture_output=True, text=True)
    wids = out.stdout.split()
    if wids:
        wid = wids[-1]
        subprocess.run(["xdotool", "windowactivate", "--sync", wid], check=False)
        subprocess.run(["xdotool", "key", "--window", wid, "alt+F4"], check=False)
        closed_externally = True
if not closed_externally:
    subprocess.run(["pkill", "-9", "-f", "MathcadPrime.exe"], check=False)
for _ in range(20):
    time.sleep(0.5)
    sk = tool("mathcad_status")
    if j(sk).get("running") is False:
        break
show("status(after external close)", sk)
check("external close detected", j(sk).get("running") is False, str(j(sk)))
rl2 = show("relaunch after stale", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
check("relaunch after stale ok", j(rl2).get("ok") is True and "com_error" not in j(rl2), str(j(rl2)))
qt2 = show("quit final", tool("mathcad_quit", {"save": "discard"}))
check("quit final ok", j(qt2).get("ok") is True, str(j(qt2)))
time.sleep(1)
st3 = show("status(final2)", tool("mathcad_status"))
check("status final2 not running", j(st3).get("running") is False)

proc.stdin.close()
try:
    proc.wait(timeout=10)
except Exception:
    proc.kill()
print(f"driver done; failures={len(failures)}")
if failures:
    print("FAILED:", failures)
    sys.exit(1)
