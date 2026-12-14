#!/usr/bin/env python3
# Walks the MCP surface over stdio: protocol errors, direct mcdx readers, then
# status -> launch -> create/open/recalc/values -> events -> open_ex -> save_as
# -> close -> quit, stale-RCW recovery (external relaunch and external close),
# and hidden-window quit. Every stdout line is checked for non-JSON or strays.
# usage: MATHCAD_MCP=/path/to/launcher python3 tools/drive.py
# optional: MATHCAD_LAUNCH_CMD="..." to relaunch Mathcad outside the server
# (or WINEPREFIX + MATHCAD_EXE); used by the stale-RCW test.
import json, os, queue, shlex, shutil, subprocess, sys, threading, time

CMD = [os.environ.get("MATHCAD_MCP", "mathcad-mcp")]
TEST_SRC = os.environ.get("MATHCAD_TEST_MCDX", "/tmp/mcp-test/test.mcdx")
if not os.path.exists(TEST_SRC):
    sys.exit("missing " + TEST_SRC)

ROOT = "/tmp/mcp-test"
drive_copy = ROOT + "/drive-copy.mcdx"
drive_ex = ROOT + "/drive-ex.mcdx"
drive_out = ROOT + "/drive-out.mcdx"
drive_created = ROOT + "/ws-created.mcdx"
for f in (drive_copy, drive_ex, drive_out, drive_created):
    if os.path.exists(f):
        os.remove(f)
os.makedirs(ROOT + "/a", exist_ok=True)
os.makedirs(ROOT + "/b", exist_ok=True)
shutil.copyfile(TEST_SRC, drive_copy)
shutil.copyfile(TEST_SRC, drive_ex)
shutil.copyfile(TEST_SRC, ROOT + "/a/same.mcdx")
shutil.copyfile(TEST_SRC, ROOT + "/b/same.mcdx")

proc = subprocess.Popen(CMD, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                        stderr=open("/tmp/mcp-drive.err", "w"), text=True, bufsize=1)
q = queue.Queue()

def reader():
    for line in proc.stdout:
        q.put(line)
threading.Thread(target=reader, daemon=True).start()

failures = []
seen_reply_ids = set()

def fail(msg):
    failures.append(msg)
    print("FAIL", msg)

def check(label, cond, detail=""):
    if cond:
        print(f"PASS {label}")
    else:
        fail(f"{label} {detail}")
    return cond

def read_obj(timeout):
    deadline = time.time() + timeout
    while True:
        rem = deadline - time.time()
        if rem <= 0:
            return None
        try:
            raw = q.get(timeout=rem)
        except queue.Empty:
            return None
        line = raw.strip()
        if not line:
            continue
        try:
            return json.loads(line)
        except Exception:
            fail("non-JSON stdout line: " + line[:200])

def wait_reply(req_id, timeout):
    deadline = time.time() + timeout
    while True:
        rem = deadline - time.time()
        if rem <= 0:
            return None
        obj = read_obj(rem)
        if obj is None:
            return None
        if not isinstance(obj, dict):
            fail("non-object stdout message: " + json.dumps(obj)[:160])
            continue
        rid = obj.get("id", "<missing>")
        key = (type(rid).__name__, rid)
        if rid == req_id and type(rid).__name__ == type(req_id).__name__:
            if key in seen_reply_ids:
                fail(f"duplicate reply for id {rid!r}")
            seen_reply_ids.add(key)
            return obj
        if key in seen_reply_ids:
            fail("duplicate/stray reply: " + json.dumps(obj)[:160])
        else:
            fail("stray or out-of-order stdout: " + json.dumps(obj)[:160])

next_id = 0
def call(method, params=None, timeout=180, req_id=None):
    global next_id
    if req_id is None:
        next_id += 1
        req_id = next_id
    msg = {"jsonrpc": "2.0", "id": req_id, "method": method}
    if params is not None:
        msg["params"] = params
    proc.stdin.write(json.dumps(msg) + "\n")
    proc.stdin.flush()
    r = wait_reply(req_id, timeout)
    if r is None:
        raise TimeoutError(f"no response to {method} (id={req_id!r}) within {timeout}s")
    return r

def send_raw(line):
    proc.stdin.write(line + "\n")
    proc.stdin.flush()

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

def j(res):
    return res.get("json") if isinstance(res, dict) else None

def jd(res):
    v = j(res)
    return v if isinstance(v, dict) else {}

def show(label, res):
    text = res.get('text', res)
    print(f"[{label}] isError={res.get('isError')} {str(text)[:400]}")
    return res

def check_rpc_error(label, r, code):
    err = r.get("error") if isinstance(r, dict) else None
    check(label, isinstance(err, dict) and err.get("code") == code, str(r)[:300])

def expect_raw_error(label, line, code, expected_id):
    send_raw(line)
    obj = read_obj(10)
    err = obj.get("error") if isinstance(obj, dict) else None
    ok = (isinstance(err, dict) and err.get("code") == code and
          isinstance(obj, dict) and obj.get("id") == expected_id and
          (expected_id is not None or "id" in obj))
    check(label, ok, str(obj)[:300])

def unzip_ok(path):
    r = subprocess.run(["unzip", "-t", path], capture_output=True, text=True)
    return r.returncode == 0

def external_launcher():
    cmd = os.environ.get("MATHCAD_LAUNCH_CMD")
    if cmd:
        return shlex.split(cmd)
    if os.environ.get("WINEPREFIX") and os.environ.get("MATHCAD_EXE"):
        return ["wine", os.environ["MATHCAD_EXE"]]
    return None

def close_window_externally():
    if not (os.environ.get("DISPLAY") and shutil.which("xdotool")):
        return False
    out = subprocess.run(["xdotool", "search", "--onlyvisible", "--name", "Mathcad Prime"],
                         capture_output=True, text=True)
    wids = out.stdout.split()
    if not wids:
        return False
    wid = wids[-1]
    subprocess.run(["xdotool", "windowactivate", "--sync", wid], check=False)
    subprocess.run(["xdotool", "key", "--window", wid, "alt+F4"], check=False)
    return True

def process_running():
    return subprocess.run(["pgrep", "-f", "MathcadPrime.exe"],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0

# ------------------------------------------------------------------ handshake
init = call("initialize", {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "drv", "version": "1"}})
print("[initialize]", json.dumps(init)[:260])
check("initialize protocolVersion", init.get("result", {}).get("protocolVersion") == "2024-11-05")

# ------------------------------------------------------------------ protocol tests
send_raw(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}))
r = call("ping", req_id="str-id-1")
check("notification gets no reply and string id echoed", r.get("id") == "str-id-1" and r.get("result") == {}, str(r)[:200])
extra = read_obj(0.3)
check("no trailing message after notification", extra is None, str(extra)[:200])
r = call("ping", req_id=9001)
check("numeric id echoed", r.get("id") == 9001 and isinstance(r["id"], int))

expect_raw_error("malformed JSON -> -32700 id null", '{"jsonrpc":"2.0","id":77,"method":', -32700, None)
expect_raw_error("batch array -> -32600 id null", '[{"jsonrpc":"2.0","id":1,"method":"ping"}]', -32600, None)
expect_raw_error("non-object JSON -> -32600 id null", '42', -32600, None)
expect_raw_error("missing method -> -32600 echoes id", '{"jsonrpc":"2.0","id":9002}', -32600, 9002)
r = call("no/such/method", req_id=9003)
check_rpc_error("unknown method -> -32601", r, -32601)
r = call("tools/call", {"name": "no_such_tool", "arguments": {}}, req_id=9004)
check_rpc_error("unknown tool -> -32602", r, -32602)
r = call("tools/call", {"name": "mathcad_status", "arguments": []}, req_id=9005)
check_rpc_error("arguments as array -> -32602", r, -32602)
r = call("tools/call", {"name": "mathcad_launch", "arguments": {"timeout_seconds": 3.5}}, req_id=9006)
check_rpc_error("non-integral integer -> -32602", r, -32602)
r = call("tools/call", {"name": "mathcad_launch", "arguments": {"timeout_seconds": "5"}}, req_id=9007)
check_rpc_error("string for integer -> -32602", r, -32602)
r = call("tools/call", {"name": "mathcad_open", "arguments": {"path": 123}}, req_id=9008)
check_rpc_error("number for string -> -32602", r, -32602)
r = call("resources/list", req_id=9009)
check_rpc_error("undeclared resources/list -> -32601", r, -32601)

# ------------------------------------------------------------------ catalog / help
tools_resp = call("tools/list")
tool_defs = tools_resp.get("result", {}).get("tools", [])
tool_names = [t["name"] for t in tool_defs]
bad_schemas = []
long_desc = []
for t in tool_defs:
    schema = t.get("inputSchema")
    try:
        if isinstance(schema, str):
            json.loads(schema)
        elif not isinstance(schema, dict):
            raise ValueError("schema not object")
    except Exception:
        bad_schemas.append(t["name"])
    if len(t.get("description", "")) > 140:
        long_desc.append(t["name"])
check("tools/list 41 tools", len(tool_names) == 41, str(len(tool_names)))
check("tools/list schemas valid", not bad_schemas, str(bad_schemas))
check("tools/list descriptions short", not long_desc, str(long_desc))
for required in ["mathcad_set_matrix", "mathcad_get_matrix", "mathcad_get_input_matrix",
                 "mathcad_get_value_as", "mathcad_get_matrix_as", "mathcad_set_values",
                 "mathcad_visible", "mathcad_active_worksheet", "mathcad_close_all",
                 "mathcad_open_ex", "mathcad_set_calculation_timeout",
                 "mathcad_subscribe_events", "mathcad_events_poll",
                 "mathcad_mcdx_info", "mathcad_mcdx_regions", "mathcad_mcdx_results",
                 "mathcad_workspace_create", "mathcad_help"]:
    check("catalog has " + required, required in tool_names)
print("  tools:", ", ".join(tool_names))

help_res = show("mathcad_help", tool("mathcad_help"))
help_text = jd(help_res).get("help", "") if isinstance(j(help_res), dict) else ""
help_lines = [ln for ln in help_text.splitlines() if ln.strip()]
check("mathcad_help non-empty, <=14 lines", 0 < len(help_lines) <= 14, str(len(help_lines)))
check("mathcad_help mentions defaults/mcdx", "workspace_create" in help_text and "active" in help_text and "mcdx" in help_text)

# ------------------------------------------------------------------ direct mcdx reader
st = show("status(before)", tool("mathcad_status"))
check("status before launch not running", jd(st).get("running") is False)

mi = show("mcdx_info", tool("mathcad_mcdx_info", {"path": drive_copy}))
check("mcdx_info entries", jd(mi).get("entryCount", 0) > 0)
check("mcdx_info regions count", jd(mi).get("regions", {}).get("count") == 15, str(jd(mi).get("regions")))
check("mcdx_info results count", jd(mi).get("results", {}).get("count") == 14, str(jd(mi).get("results")))
check("mcdx_info has calculation", "calculation" in j(mi))

regions = show("mcdx_regions", tool("mathcad_mcdx_regions", {"path": drive_copy}))
rlist = jd(regions).get("regions", [])
check("mcdx_regions count", jd(regions).get("count") == 15, str(jd(regions).get("count")))
check("mcdx_regions math rendered", any("T(t):=" in r.get("content", "") for r in rlist))
check("mcdx_regions text extracted", any(r.get("type") == "text" and "body temp" in r.get("content", "") for r in rlist))
check("mcdx_regions label extracted", any(r.get("label") == "t_max" for r in rlist))
check("mcdx_regions plot parsed", any(r.get("type") == "plot" and "xyPlot" in r.get("plotType", "") for r in rlist))

results = show("mcdx_results", tool("mathcad_mcdx_results", {"path": drive_copy}))
reslist = jd(results).get("results", [])
check("mcdx_results count", jd(results).get("count") == 14, str(jd(results).get("count")))
check("mcdx_results has errors", any("errors" in r for r in reslist))
check("mcdx_results has trace", any("trace" in r for r in reslist))
check("mcdx_results has region refs", any(r.get("regions") for r in reslist))
missing = show("mcdx_info missing", tool("mathcad_mcdx_info", {"path": ROOT + "/does-not-exist.mcdx"}))
check("mcdx_info missing is error", missing.get("isError") is True)

launched = False
mathcad_could_start = False
try:
    # ------------------------------------------------------------------ launch
    t0 = time.time()
    launch_res = show("launch", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
    print(f"  launch took {time.time()-t0:.1f}s")
    check("launch ok", jd(launch_res).get("ok") is True)
    mathcad_could_start = True
    launched = True
    sa = show("status(after)", tool("mathcad_status"))
    check("status after launch running", jd(sa).get("running") is True)
    old_pid = jd(sa).get("pid")

    sub = show("subscribe_events", tool("mathcad_subscribe_events", {"enabled": True}))
    check("subscribe_events ok", jd(sub).get("ok") is True and jd(sub).get("return_code") == 0, str(sub))
    sub2 = show("subscribe_events again (no duplicate registration)", tool("mathcad_subscribe_events", {"enabled": True}))
    check("second subscribe ok", jd(sub2).get("ok") is True and jd(sub2).get("return_code") == 0, str(sub2))

    # ------------------------------------------------------------------ workspace_create workflow
    wc = show("workspace_create", tool("mathcad_workspace_create", {"path": drive_created}))
    wcj = j(wc)
    check("workspace_create ok fields", not wc.get("isError") and wcj.get("index") is not None and
          wcj.get("name") == "ws-created" and wcj.get("title") == "ws-created" and
          wcj.get("active") is True and wcj.get("fullName", "").endswith("ws-created.mcdx"), str(wcj)[:300])
    check("workspace_create file exists + unzip -t", os.path.exists(drive_created) and unzip_ok(drive_created))
    wc_idx = wcj.get("index")
    # active-worksheet defaults: no index/worksheet
    stt = show("set_title default active", tool("mathcad_set_title", {"title": "agent flow"}))
    check("set_title default active ok", jd(stt).get("ok") is True)
    aw = show("active_worksheet after create", tool("mathcad_active_worksheet", {}))
    check("active_worksheet is created sheet", jd(aw).get("index") == wc_idx and jd(aw).get("title") == "agent flow" and jd(aw).get("active") is True, str(j(aw))[:300])
    check("recalculate default active", j(show("recalculate default active", tool("mathcad_recalculate", {}))).get("ok") is True)
    check("save default active", j(show("save default active", tool("mathcad_save", {}))).get("ok") is True)
    check("created file still valid after save", os.path.exists(drive_created) and unzip_ok(drive_created))
    check("close default active", j(show("close default active", tool("mathcad_close", {"save": "discard"}))).get("ok") is True)
    lw0 = show("list after close created", tool("mathcad_list_worksheets"))
    lw0j = j(lw0) if isinstance(j(lw0), list) else []
    check("created sheet gone", all(x.get("fullName") != wcj.get("fullName") for x in lw0j), str(lw0j)[:200])

    # ------------------------------------------------------------------ open copy, name/path/default addressing
    opened = show("open copy", tool("mathcad_open", {"path": drive_copy}))
    check("open copy ok", not opened.get("isError") and "index" in j(opened) and jd(opened).get("active") is True)
    idx = jd(opened).get("index", 0)
    ws_name = jd(opened).get("name", "")

    l2 = show("list2", tool("mathcad_list_worksheets"))
    l2j = j(l2)
    active_flags = [x.get("active") for x in l2j if isinstance(x, dict)] if isinstance(l2j, list) else []
    check("list2 includes settings + one active", isinstance(l2j, list) and len(l2j) >= 2 and
          "workingDirectory" in l2j[0] and "tabName" in l2j[0] and
          "active" in l2j[0] and active_flags.count(True) == 1, str(l2j)[:300])
    aw2 = tool("mathcad_active_worksheet")
    check("active flag matches active_worksheet", [x["index"] for x in l2j if x.get("active") is True] == [jd(aw2).get("index")])
    inp = show("inputs by worksheet name", tool("mathcad_inputs", {"worksheet": ws_name}))
    check("worksheet name addressing", not inp.get("isError") and jd(inp).get("count") == 0)
    act = show("activate by worksheet path", tool("mathcad_activate", {"worksheet": drive_copy}))
    check("worksheet path addressing", jd(act).get("ok") is True)
    # default active addressing after activation
    inp_def = show("inputs default active", tool("mathcad_inputs", {}))
    check("inputs default active", not inp_def.get("isError") and jd(inp_def).get("count") == 0)
    out_def = show("outputs default active", tool("mathcad_outputs", {}))
    check("outputs default active", not out_def.get("isError") and jd(out_def).get("count") == 0)
    st_def = show("set_title default active 2", tool("mathcad_set_title", {"title": "drive test"}))
    check("set_title default active 2 ok", jd(st_def).get("ok") is True)
    aw3 = show("active_worksheet title", tool("mathcad_active_worksheet", {}))
    check("active worksheet title changed", jd(aw3).get("title") == "drive test", str(j(aw3))[:200])
    unk = show("unknown worksheet name", tool("mathcad_inputs", {"worksheet": "no-such-sheet"}))
    check("unknown worksheet name is error", unk.get("isError") is True)
    # file-not-found path check
    missing_open = show("open missing file", tool("mathcad_open", {"path": ROOT + "/nope.mcdx"}))
    check("open missing file isError", missing_open.get("isError") is True)
    check("recalculate", j(show("recalculate", tool("mathcad_recalculate", {"index": idx}))).get("ok") is True)
    check("inputs", j(show("inputs", tool("mathcad_inputs", {"index": idx}))).get("count") == 0)
    check("outputs", j(show("outputs", tool("mathcad_outputs", {"index": idx}))).get("count") == 0)

    # ambiguous same-named sheets in different directories
    oa = show("open a/same.mcdx", tool("mathcad_open", {"path": ROOT + "/a/same.mcdx"}))
    ob = show("open b/same.mcdx", tool("mathcad_open", {"path": ROOT + "/b/same.mcdx"}))
    check("opened two same-named sheets", not oa.get("isError") and not ob.get("isError") and
          jd(oa).get("name") == "same" and jd(ob).get("name") == "same", str([j(oa), j(ob)])[:300])
    amb = show("ambiguous name", tool("mathcad_inputs", {"worksheet": "same"}))
    check("ambiguous name isError with clear text", amb.get("isError") is True and "ambiguous" in amb.get("text", ""), amb.get("text", "")[:200])
    pa = show("same by full path a", tool("mathcad_inputs", {"worksheet": ROOT + "/a/same.mcdx"}))
    pb = show("same by full path b", tool("mathcad_inputs", {"worksheet": ROOT + "/b/same.mcdx"}))
    check("full path resolves ambiguous", not pa.get("isError") and not pb.get("isError"))
    ca1 = show("close a/same", tool("mathcad_close", {"worksheet": ROOT + "/a/same.mcdx", "save": "discard"}))
    ca2 = show("close b/same", tool("mathcad_close", {"worksheet": ROOT + "/b/same.mcdx", "save": "discard"}))
    check("closed both same-named sheets by path", jd(ca1).get("ok") is True and jd(ca2).get("ok") is True)

    # ------------------------------------------------------------------ values on missing alias + isError consistency
    sv = show("set_value missing alias", tool("mathcad_set_value", {"index": idx, "alias": "x", "value": 3}))
    check("set_value missing alias rc=1 isError", sv.get("isError") is True and jd(sv).get("return_code") == 1 and jd(sv).get("ok") is False)
    gv = show("get_value missing alias", tool("mathcad_get_value", {"index": idx, "alias": "x"}))
    check("get_value missing alias error_code=1 isError", gv.get("isError") is True and jd(gv).get("error_code") == 1 and "real" not in j(gv))

    sm = show("set_matrix missing alias", tool("mathcad_set_matrix", {"index": idx, "alias": "x", "values": [[1, 2], [3, 4]], "units": ""}))
    check("set_matrix missing alias rc=1 isError", sm.get("isError") is True and jd(sm).get("return_code") == 1 and jd(sm).get("rows") == 2 and jd(sm).get("element_errors") == 0)
    gm = show("get_matrix missing alias", tool("mathcad_get_matrix", {"index": idx, "alias": "x"}))
    check("get_matrix missing alias error_code=1 isError", gm.get("isError") is True and jd(gm).get("error_code") == 1)
    gim = show("get_input_matrix missing alias", tool("mathcad_get_input_matrix", {"index": idx, "alias": "x"}))
    check("get_input_matrix missing alias error_code=1 isError", gim.get("isError") is True and jd(gim).get("error_code") == 1)
    gva = show("get_value_as missing alias", tool("mathcad_get_value_as", {"index": idx, "alias": "x", "units": "m"}))
    check("get_value_as missing alias error_code=1 isError", gva.get("isError") is True and jd(gva).get("error_code") == 1 and jd(gva).get("units") == "m")
    gma = show("get_matrix_as missing alias", tool("mathcad_get_matrix_as", {"index": idx, "alias": "x", "units": "m"}))
    check("get_matrix_as missing alias error_code=1 isError", gma.get("isError") is True and jd(gma).get("error_code") == 1 and jd(gma).get("units") == "m")
    gs = show("get_string missing alias", tool("mathcad_get_string", {"index": idx, "alias": "x"}))
    check("get_string missing alias null + error", gs.get("isError") is True and jd(gs).get("value") is None, str(j(gs)))
    gx = show("get_sexpr missing alias", tool("mathcad_get_sexpr", {"index": idx, "alias": "x"}))
    check("get_sexpr missing alias null + error", gx.get("isError") is True and jd(gx).get("value") is None, str(j(gx)))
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
    check("set_values batch results isError", batch.get("isError") is True and jd(batch).get("ok") is False and jd(batch).get("count") == 4 and
          all(r.get("return_code") == 1 for r in jd(batch).get("results", [])), str(j(batch)))
    miss_val = show("set_values item missing value", tool("mathcad_set_values", {
        "index": idx, "items": [{"alias": "b", "type": "string"}]
    }))
    check("set_values item missing value isError", miss_val.get("isError") is True, str(miss_val)[:200])
    r = call("tools/call", {"name": "mathcad_set_values", "arguments": {
        "index": idx, "items": [{"alias": "b", "type": "string", "value": 123}]
    }}, req_id=9100)
    check_rpc_error("set_values item wrong value type -> -32602", r, -32602)
    r = call("tools/call", {"name": "mathcad_set_value", "arguments": {"index": idx, "alias": "x", "value": "nope"}}, req_id=9101)
    check_rpc_error("set_value non-numeric value -> -32602", r, -32602)

    vb = show("visible get", tool("mathcad_visible", {}))
    check("visible get true", jd(vb).get("visible") is True)
    voff = show("visible false", tool("mathcad_visible", {"visible": False}))
    check("visible false", jd(voff).get("visible") is False)
    von = show("visible true", tool("mathcad_visible", {"visible": True}))
    check("visible true", jd(von).get("visible") is True)
    ctd = show("set_calculation_timeout default active", tool("mathcad_set_calculation_timeout", {"seconds": 60}))
    check("set_calculation_timeout default active", jd(ctd).get("seconds") == 60, str(j(ctd)))
    ct = show("set_calculation_timeout", tool("mathcad_set_calculation_timeout", {"index": idx, "seconds": 60}))
    check("set_calculation_timeout", jd(ct).get("seconds") == 60, str(j(ct)))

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
          all(v == 0 for v in jd(oex).get("optionResults", {}).values()) and
          len(jd(oex).get("optionResults", {})) == 4, str(j(oex)))
    show("list after open_ex", tool("mathcad_list_worksheets"))

    # drain earlier events, then one save_as; duplicate subscription would double them
    tool("mathcad_events_poll", {"max": 500})
    save_as = show("save_as", tool("mathcad_save_as", {"index": idx, "path": drive_out}))
    check("save_as ok", jd(save_as).get("ok") is True and os.path.exists(drive_out))
    events_poll = show("events poll (after mutation)", tool("mathcad_events_poll", {"max": 50}))
    evs = jd(events_poll).get("events", [])
    types = [e.get("type") for e in evs]
    check("events poll non-empty", jd(events_poll).get("count", 0) > 0 and
          {"OnWorksheetSaved", "OnWorksheetRenamed"} & set(types), str(j(events_poll)))
    check("no duplicate event delivery", types.count("OnWorksheetSaved") <= 1 and types.count("OnWorksheetRenamed") <= 1, str(types))
    unsub = show("unsubscribe events", tool("mathcad_subscribe_events", {"enabled": False}))
    check("unsubscribe events ok", jd(unsub).get("ok") is True)

    # close by output path; verify it disappeared
    cls = show("close copy by path", tool("mathcad_close", {"worksheet": drive_out, "save": "discard"}))
    check("close copy ok", jd(cls).get("ok") is True)
    l3 = j(show("list3", tool("mathcad_list_worksheets")))
    check("closed sheet gone from list", isinstance(l3, list) and
          all("drive-out.mcdx" not in x.get("fullName", "") for x in l3) and
          any("drive-ex.mcdx" in x.get("fullName", "") for x in l3), str(l3)[:300])
    ca = show("close_all", tool("mathcad_close_all", {"save": "discard"}))
    check("close_all ok", jd(ca).get("ok") is True and jd(ca).get("remaining") == 0, str(j(ca)))
    l4 = show("list4", tool("mathcad_list_worksheets"))
    l4j = j(l4)
    check("close_all leaves zero user worksheets", isinstance(l4j, list) and
          all(x.get("fullName") == "" and x.get("name", "").lower().startswith("untitled") and x.get("modified") is False for x in l4j),
          str(l4j)[:300])

    # quit with a worksheet open reports its flags
    tool("mathcad_open", {"path": drive_copy})
    qt = show("quit", tool("mathcad_quit", {"save": "discard"}))
    qtj = j(qt)
    check("quit ok and reports flags", qtj.get("ok") is True and qtj.get("was_running") is True and
          qtj.get("closed", 0) >= 1 and qtj.get("close_failures") == 0 and
          "graceful" in qtj and "forced_kill" in qtj, str(qtj))
    time.sleep(1)
    st1 = show("status(after quit)", tool("mathcad_status"))
    check("status after quit not running", jd(st1).get("running") is False)

    # ------------------------------------------------------------------ stale RCW: external kill + relaunch
    rl1 = show("relaunch for stale test", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
    check("relaunch ok", jd(rl1).get("ok") is True)
    st_rl = show("status(relaunched)", tool("mathcad_status"))
    check("relaunched status running", jd(st_rl).get("running") is True and "com_error" not in j(st_rl), str(j(st_rl))[:200])

    ext = external_launcher()
    if ext and close_window_externally():
        # A graceful external close keeps Wine COM healthy; force-kill would
        # wedge CLSID activation until wineserver restarts.
        for _ in range(40):
            time.sleep(0.5)
            if not process_running():
                break
        subprocess.Popen(ext, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(120):
            time.sleep(0.5)
            if process_running():
                break
        time.sleep(7)
        # first COM call must reattach to the new process, before any status call
        lw_stale = None
        for _ in range(40):
            lw_stale = show("list_worksheets after external relaunch (before status)", tool("mathcad_list_worksheets"))
            if not lw_stale.get("isError") and isinstance(j(lw_stale), list):
                break
            time.sleep(1)
        check("stale RCW reattached on list_worksheets", lw_stale is not None and not lw_stale.get("isError") and isinstance(j(lw_stale), list), str(lw_stale)[:250])
        st_new = show("status(new pid)", tool("mathcad_status"))
        check("new pid after external relaunch", jd(st_new).get("running") is True and jd(st_new).get("pid") != old_pid, str(jd(st_new))[:200])
        # launch when already running attaches directly (no window wait), also when hidden
        la_running = tool("mathcad_launch", {"timeout_seconds": 10}, timeout=30)
        check("launch while already running ok", jd(la_running).get("ok") is True and jd(la_running).get("started") is False, str(jd(la_running))[:200])
        tool("mathcad_visible", {"visible": False})
        la_hidden = tool("mathcad_launch", {"timeout_seconds": 10}, timeout=30)
        check("launch while hidden already running ok", jd(la_hidden).get("ok") is True and jd(la_hidden).get("started") is False, str(jd(la_hidden))[:200])
        tool("mathcad_visible", {"visible": True})
    else:
        print("SKIP external relaunch stale-RCW test (needs xdotool and MATHCAD_LAUNCH_CMD or WINEPREFIX+MATHCAD_EXE)")

    # ------------------------------------------------------------------ external window close -> stale recovery
    closed_externally = close_window_externally()
    if closed_externally:
        for _ in range(40):
            time.sleep(0.5)
            sk = tool("mathcad_status")
            if jd(sk).get("running") is False:
                break
        show("status(after external close)", sk)
        check("external close detected", jd(sk).get("running") is False, str(j(sk))[:200])
        rl2 = show("relaunch after stale", tool("mathcad_launch", {"timeout_seconds": 120}, timeout=240))
        check("relaunch after stale ok", jd(rl2).get("ok") is True and "com_error" not in jd(rl2), str(j(rl2))[:200])
        lw_rl2 = tool("mathcad_list_worksheets")
        check("list after relaunch ok", not lw_rl2.get("isError") and isinstance(j(lw_rl2), list), str(lw_rl2)[:200])
    else:
        print("SKIP external window close test (needs DISPLAY + xdotool)")

    # ------------------------------------------------------------------ hidden-window quit stays graceful
    hv = show("hide Mathcad", tool("mathcad_visible", {"visible": False}))
    check("hidden visible false", jd(hv).get("visible") is False)
    tool("mathcad_open", {"path": drive_copy})
    qh = show("quit hidden", tool("mathcad_quit", {"save": "discard"}))
    qhj = jd(qh)
    check("hidden quit graceful without force kill", qhj.get("ok") is True and qhj.get("forced_kill") is False and
          qhj.get("close_failures") == 0, str(qhj))
    time.sleep(1)
    stf = show("status(final)", tool("mathcad_status"))
    check("final status not running", jd(stf).get("running") is False)
finally:
    try:
        if proc.poll() is None and mathcad_could_start:
            tool("mathcad_quit", {"save": "discard"}, timeout=25)
    except Exception as ex:
        print("cleanup quit tool failed:", ex)
    try:
        if proc.poll() is None and mathcad_could_start:
            tool("mathcad_kill", {}, timeout=15)
    except Exception as ex:
        print("cleanup kill tool failed:", ex)
    try:
        proc.stdin.close()
    except Exception:
        pass
    try:
        proc.wait(timeout=10)
    except Exception:
        proc.kill()
    if process_running():
        subprocess.run(["pkill", "-9", "-f", "MathcadPrime.exe"], check=False)

time.sleep(0.3)
while not q.empty():
    extra = read_obj(0.1)
    if extra is not None:
        fail("stray stdout after end: " + json.dumps(extra)[:160])
    if not q.empty() and extra is None:
        q.get_nowait()
        fail("non-JSON stdout after end")

print(f"driver done; failures={len(failures)}")
if failures:
    print("FAILED:", failures)
    sys.exit(1)
