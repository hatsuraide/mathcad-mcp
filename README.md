# mathcad-mcp

MCP server that drives **Mathcad Prime 12** through its COM automation server,
and reads `.mcdx` / `.mctx` packages directly without a running Mathcad.

It runs as a Windows .NET 8 console app inside a Wine prefix, so it shares the
prefix, the COM registration (`MathcadPrime.Application`) and the Mathcad
process. The MCP client on the host side spawns a small launcher script of
your own; JSON-RPC goes over stdio.

```
client (opencode / Claude Desktop)
  └─ launcher script (yours)               # wine "C:\Program Files\dotnet\dotnet.exe" MathcadMcp.dll
       ├─ COM: MathcadPrime.Application     # MathcadPrime.exe (GUI, already running or launched here)
       └─ direct zip/XML reader              # .mcdx/.mctx, works with Mathcad stopped
```

## Why COM and not Ptc.Core

`Ptc.Core.dll` is the app's own support library (settings, schemas, WPF helpers,
licensing) and is loaded *inside* `MathcadPrime.exe`; it is not an automation
entry point. The driving surface is the COM server that ships next to it —
`Ptc.MathcadPrime.Automation.dll`, ProgID `MathcadPrime.Application`,
CLSID `{A00E8B95-D415-433F-A04E-D298A54A7BB7}`, LocalServer32
`MathcadPrime.exe`. That is what this server talks to.

## Tools

### Session / application

| tool | does |
| --- | --- |
| `mathcad_status` | running?, pid, version, open worksheet count, visibility, active worksheet |
| `mathcad_launch` | start Mathcad (GUI) if needed, wait for the main window and COM, attach |
| `mathcad_quit` | close every worksheet with the save option, request clean exit, force-kill only if needed; reports `closed`, `close_failures`, `graceful`, `forced_kill` and refuses to force-kill when a close failed |
| `mathcad_kill` | force-terminate Mathcad (process tree) |
| `mathcad_visible` | get or set `Application.Visible` (`{visible?: bool}`) |
| `mathcad_active_worksheet` | info about `Application.ActiveWorksheet` (or `{"active":null}`) |
| `mathcad_close_all` | close every worksheet (`save` defaults `discard`); closes the leftover blank sheet too, returns `{ok, closed, remaining}` |
| `mathcad_open` | open a worksheet, or create a new one (empty path); returns worksheet info incl. `active` |
| `mathcad_open_ex` | open with `OpenEx` + `WorksheetReadonlyOptions` (see below) |
| `mathcad_list_worksheets` | index, name, title, full path, modified/readOnly, `active`, working dir, tab name, closing prompt, displayed path, calculation timeout |
| `mathcad_workspace_create` | create a new worksheet, optionally save to `path`, set `title` (default file name or `Untitled`), returns `{index, name, fullName, title, active}` |
| `mathcad_help` | return a short cheat sheet (`{"help": "..."}`) of tools, defaults and workflow |
| `mathcad_activate` | bring a worksheet forward |
| `mathcad_close` | close one worksheet (`save`, `prompt`, `discard`; default `discard`) |
| `mathcad_save` / `mathcad_save_as` | save in place / under a new path |
| `mathcad_recalculate` | `Worksheet.Synchronize()` — full recalculation |
| `mathcad_pause` / `mathcad_resume` | pause / resume calculation |
| `mathcad_set_title` | set the worksheet title |
| `mathcad_set_calculation_timeout` | set `Worksheet.DefaultCalculationTimeout` (seconds) |

### Worksheet controls / values

| tool | does |
| --- | --- |
| `mathcad_inputs` / `mathcad_outputs` | list Input/Output-control aliases |
| `mathcad_set_value` / `mathcad_get_value` | numeric value on an input / from an output by alias |
| `mathcad_get_input_value` | read an input by alias (`InputGetValue`) |
| `mathcad_get_value_as` | read an output converted to `units` (`OutputGetRealValueAs`; returns real + units + error code) |
| `mathcad_set_string` / `mathcad_get_string` | string value by alias |
| `mathcad_set_sexpr` / `mathcad_get_sexpr` | S-expression value by alias |
| `mathcad_set_matrix` | `CreateMatrix` + `SetMatrixElement` + `SetMatrixValue` on an input alias |
| `mathcad_get_matrix` | `OutputGetMatrixValue` as rows/columns/values JSON arrays |
| `mathcad_get_input_matrix` | `InputGetMatrixValue` as rows/columns/values JSON arrays |
| `mathcad_get_matrix_as` | `OutputGetMatrixValueAs` converted to `units` |
| `mathcad_set_values` | batch `CreateValuesSetter` + `AddScalarValue`/`AddStringValue`/`AddSExprValue`/`AddMatrixValue` + `SetValues(timeout_seconds)`, returns per-item return codes |

### Events

| tool | does |
| --- | --- |
| `mathcad_subscribe_events` | `{enabled?: bool}` register/unregister the `IMathcadPrimeEvents2` COM sink |
| `mathcad_events_poll` | `{max?}` drain queued events as JSON |

### Direct package reader (no Mathcad needed)

| tool | does |
| --- | --- |
| `mathcad_mcdx_info` | zip entries, core properties (title/creator), calculation settings, region counts, worksheet dimensions, result summary |
| `mathcad_mcdx_regions` | one entry per region from `mathcad/worksheet.xml`: id, type, label/alias, math expression or text content, result refs, geometry |
| `mathcad_mcdx_results` | cached result values, errors/warnings, trace summary and region references from `mathcad/result.xml`, plus embedded symbolic results |

## Worksheet addressing

Every tool that takes a worksheet accepts either:

* `index` — **0-based** (`Worksheets.Item(0)` is the first sheet), or
* `worksheet` — a worksheet name or full path, matched case-insensitively.
  An argument containing a path separator (or a drive letter) must match the
  full path; a bare name matches `Name` or the file name/stem and errors as
  ambiguous when two open sheets share it. Linux paths are mapped to `Z:\...`
  before comparison, so `/tmp/x/foo.mcdx` matches `Z:\tmp\x\foo.mcdx`.

When both `index` and `worksheet` are omitted, the tool acts on the **active
worksheet** (`Application.ActiveWorksheet`); if none is active it returns a
clear error. `mathcad_list_worksheets` and `mathcad_status` report `active`
on each worksheet.

### Typical agent workflow

1. `mathcad_workspace_create {path?, title?}` — new worksheet, optional save, title.
2. Set values (`mathcad_set_value`, `mathcad_set_values`, ...); alias tools need
   Input Control / Output Control regions, discover them with `mathcad_inputs`
   / `mathcad_outputs`.
3. `mathcad_recalculate` (omitting the index acts on the active sheet).
4. Read outputs (`mathcad_get_value`, `mathcad_get_matrix`, ...).
5. `mathcad_save` / `mathcad_save_as`, then `mathcad_close` (defaults to
   `save:"discard"`).
6. `mathcad_help` gives the same cheat sheet in-band.

### Paths

Linux paths are mapped to `Z:\...` automatically. Forward slashes in Windows
paths are normalized to backslashes, `~` expands to the host home mapped under
`Z:`, and relative paths resolve against the server process working directory.
`mathcad_open` / `mathcad_open_ex` reject a missing file before calling COM.

## OpenEx options

`mathcad_open_ex` takes `options` with the `WorksheetReadonlyOptionNames` enum
names:

| option | value |
| --- | --- |
| `FileLocationHistoryDisabled` | bool |
| `CaseInsensitiveAliasComparisonEnabled` | bool |
| `RequestToUpdateInputsEnabled` | bool |
| `OperationsWithEnabledStateGeneration` | `WorksheetOperations` flags: `0` (None) or `1` (Save); `false`/`true` and `"None"`/`"Save"` are accepted too |

Each option's `SetOptionValue` return code is reported in `optionResults`
(`0` = S_OK accepted, `1` = S_FALSE rejected). All four options were accepted
in the Wine end-to-end run.

## Events under Wine

The sink implements the exact `IMathcadPrimeEvents2` GUID/vtable contract and
is registered with `Application.InitializeEvents2(sink, true)`. It works under
Wine in the tested prefix: `InitializeEvents2` returns `0` (S_OK), and
`mathcad_events_poll` received `OnWorksheetRenamed` and `OnWorksheetSaved`
after `mathcad_save_as`. Events are queued in a bounded queue (500, oldest
dropped with a counter in the poll response). `UnsubscribeEvent` is called for
all event ids when `enabled:false`. Callbacks carry document names and scalar
flags; interface-pointer payloads (selected inputs/outputs, states, conflict
collections, update setter) are recorded only as present/absent flags, not
marshalled into JSON.

## Lifecycle / error handling

* Before each COM use the server checks that `MathcadPrime.exe` is running and
  probes the cached RCW with `GetVersion()`. If the process is gone it returns
  a clean tool error; if the RCW is stale (for example after the user closed
  Mathcad and it was relaunched) it logs the failure, drops the RCW and
  reattaches. This was exercised end to end by closing Mathcad from outside
  and relaunching through the same server process.
* `mathcad_quit` closes worksheets with the requested save option, restores
  `Visible` if needed, then posts `WM_CLOSE` to the main window so Mathcad can
  unregister COM cleanly; only if it has not exited after ~20 s does it
  force-kill the process tree. If any worksheet close failed or worksheets
  remain open (for example a pending prompt), it returns `ok:false` with
  `close_failures`/`remaining` and does **not** force-kill.
* COM exceptions never crash the server: `TargetInvocationException` is
  unwrapped, COM `HRESULT`s are included, and tool calls return `isError: true`
  with the JSON payload carrying `ok:false`, `error` or a nonzero `error_code`.
* Tool calls run on a dedicated worker thread with a finite default timeout
  (180 s; `mathcad_launch` adds its `timeout_seconds`) so `ping` and
  notifications still get answered while a COM call is slow. A timed-out call
  returns `isError:true`; the COM operation itself cannot be interrupted.
  `mathcad_set_values` has `timeout_seconds` default 10 (-1 waits indefinitely).
* **Event reset:** stopping/relaunching/killing disables the sink and clears the
  event queue; subscribing again while already subscribed is a no-op.
* **Matrix late binding:** the Matrix proxy's COM type info trips the C#
  dynamic binder under Wine (`TYPE_E_ELEMENTNOTFOUND` in
  `ITypeInfo.GetFuncDesc`), so matrix property/method calls use reflection
  `InvokeMember` on the COM object instead of `dynamic`. `GetMatrixElement`'s
  third parameter is by-ref and is invoked with a `ParameterModifier`. All
  other objects use normal dynamic dispatch.

## Protocol behaviour

stdout carries newline-delimited JSON-RPC 2.0 only; diagnostics go to stderr.
Nothing is stripped or rewritten on stdout.

* Parse errors get `-32700` with `id: null`; batches, non-object JSON and a
  missing/non-string `method` get `-32600` (echoing `id` when present).
* Unknown methods, including undeclared `resources/list` / `prompts/list`, get
  `-32601`. Unknown tools, non-object `arguments`, wrong argument types and
  non-integral integers for integer parameters get `-32602`.
* Notifications (no `id`) never get a reply. String and numeric ids are echoed
  as sent.
* Tool-level failures are normal results with `isError: true` whenever the
  payload says `ok:false`, carries `error`, or has a nonzero `error_code`.
* `initialize` negotiates `protocolVersion` against the supported list
  (`2024-11-05`, `2025-03-26`, `2025-06-18`).

## Direct `.mcdx` / `.mctx` reader

The reader needs no Mathcad process and no COM. It opens the OOXML zip
directly; under Wine both `/tmp/...` and `Z:\tmp\...` paths resolve. It is
read-only: it never evaluates or modifies a worksheet.

### `mathcad_mcdx_info`

Reads entries, `docProps/core.xml` (title/creator/lastModifiedBy/revision,
absent keys reported as null), `docProps/app.xml`, `mathcad/settings/calculation.xml`
(array origin, tolerances, precision, unit system, recalculation/exact flags),
counts regions by type, computes the worksheet bounding box from region
geometry, and summarises `mathcad/result.xml` (result count, values, errors,
warnings, traces, calculation statuses).

### `mathcad_mcdx_regions`

Parses `mathcad/worksheet.xml` (namespaces `worksheet50` and `math50`) and
returns every `<region>` (including nested regions, with `parentRegionId`):

* `regionId`, `type` (the region's content element: `math`, `text`, `plot`,
  `picture`, `solveblock`, `reference`, `Area`, etc.)
* math regions: `mathType` (`define`, `eval`, `symEval`, ...), `label` from
  the definition LHS (e.g. `T`, `t_max`), `content` rendered from the math50
  tree (operators, function application, powers, derivatives, solve/assume
  commands, XAML subscripts/superscripts in identifiers), and
  `symbolicResult` from embedded `<ml:symResult>` where present
* text regions: `content` extracted from the related FlowDocument
  `.XamlPackage` (nested zip containing `Xaml/Document.xaml`) via the
  `item-idref` → `mathcad/_rels/worksheet.xml.rels` relationship
* plot regions: `plotType`, `equations` rendered from plot equations,
  `tracePoints`
* `resultRefs` (math resultRef, trace refs, axis domain refs), optional
  `alias` if present as an alias attribute/property, and `geometry`
* unknown or empty region structures include `raw`: the region XML truncated
  to 2000 chars

### `mathcad_mcdx_results`

Parses `mathcad/result.xml` (namespace `result10`) and returns one entry per
`<resultData>`:

* `resultId`, `status`, `regions` (mapped by `resultRef` in `worksheet.xml`),
  `warnings`, and `errors` (`errorId`, `errorNodeHandle`, code, argument,
  message)
* `value` for `<result>`: numbers, complex `{real,imag}`, strings, matrices
  (best effort from the math50 value shape; other shapes fall back to raw)
* `trace` for `Trace2dResult`: type, range/result min/max, vector metadata and
  point count with first/last 3 samples
* `embeddedSymbolicResults`: every `<ml:symResult>` embedded in
  `worksheet.xml` with its region id, returned even when `result.xml` is
  missing (e.g. a worksheet saved with calculation cache off)

### What it can and cannot recover

* **Cached results only.** Values in `result.xml` are whatever Mathcad last
  saved. A worksheet saved with `cache-worksheet="false"` or never recalculated
  can have no `result.xml` or stale/empty result entries. The reader does not
  recalculate.
* **Expressions, not a Mathcad parser.** Math50 XML is rendered to readable
  text (`T(t):=-0.16*t^3 + ...`), which is lossy: formatting, exact
  Mathcad display precedence, units and symbolic internals are not guaranteed
  to round-trip.
* **Text regions** are recovered from the FlowDocument XAML packages
  referenced by the worksheet relationships; formatting is flattened to text
  lines.
* **Labels vs aliases.** `label` comes from the math definition LHS. Input /
  Output control `alias` values are only returned if the package stores them
  as a recognisable alias attribute/property in the XML; the sample worksheets
  here have no Input/Output controls and the package's internal control
  structures were not fully decoded, so control aliases may be absent even if
  Mathcad shows them.
* Result value parsing covers the shapes seen in real Prime 12 files
  (real/complex/string/matrix/trace); unknown shapes are returned as truncated
  raw XML rather than guessed.

## Build and install

```sh
dotnet build -c Release MathcadMcp.csproj
# copy into the prefix:  $WINEPREFIX/drive_c/Program Files/mathcad-mcp/
```

Then point a launcher script at it — MCP clients cannot use an environment of
their own, so the script carries `WINEPREFIX`:

```sh
#!/usr/bin/env bash
export WINEPREFIX="$HOME/.wine-mathcad"     # your prefix
export WINEDEBUG=${WINEDEBUG:--all}
exec wine "C:\Program Files\dotnet\dotnet.exe" \
          "C:\Program Files\mathcad-mcp\MathcadMcp.dll" "$@"
```

If your Mathcad setup needs DLL overrides for calculations (the MSVC runtime
that ships with Mathcad instead of Wine's builtin), export them here the same
way the app's own launcher does.

Client config (opencode):

```json
{
  "mcp": {
    "mathcad": {
      "type": "local",
      "command": ["/absolute/path/to/mathcad-mcp-launcher"],
      "enabled": true
    }
  }
}
```

MCP clients do not expand `~` or environment variables in `command`, so give it
the absolute path of the launcher.

Claude Desktop uses `"mcpServers": { "mathcad": { "command": "...", "args": [] } }`.

## Verified end to end (Wine 11.23, Prime 12.0.0.1)

`tools/drive.py` walks the whole surface through stdio. Point it at any small
worksheet you can copy around (`MATHCAD_TEST_MCDX=/path/to/test.mcdx`); it
copies that to scratch files under `/tmp/mcp-test/`. For the external-relaunch
stale-RCW check set `MATHCAD_LAUNCH_CMD` (or `WINEPREFIX` + `MATHCAD_EXE`); the
stale and hidden-window checks need `xdotool` and `DISPLAY`, and the script can
force-kill Mathcad as a fallback. Last run (41 tools, 125 checks, 0 failures):

```
protocol            malformed -32700; batch/non-object/missing-method -32600;
                    unknown method -32601; unknown tool/arguments-array/wrong types -32602;
                    notification silent; string + numeric ids echoed
tools/list          41 tools, schemas valid, descriptions short
mathcad_help        non-empty cheat sheet (<=14 lines)
mcdx_*              entries, calculation, 15 regions, 14 results (Mathcad stopped)
launch              ok, started true, version 12.0.0.1; already-running and hidden attach ok
workspace_create    file exists, unzip -t ok, default title, active true
active default      set_title/recalc/save/close with no index hit the active sheet
list/status         active flag on every worksheet, one active, matches active_worksheet
ambiguous name      two same-named files in a/b -> isError; full paths resolve
missing alias       all error_code/return_code errors carry isError true
set_values          missing value isError; wrong value type -> -32602
open_ex/save_as     options accepted; events polled once (no duplicate delivery)
close_all           remaining 0 user worksheets (Mathcad keeps a pristine blank)
quit                ok, closed/close_failures/graceful/forced_kill reported
stale RCW           external graceful close + external relaunch, new pid, list_worksheets reattaches
hidden quit         Visible=false then quit -> graceful true, forced_kill false
final status        running false; stdout had no non-JSON or stray/duplicate lines
```

## Behaviour worth knowing

* **Launch is GUI-first.** Starting Mathcad purely through COM (`-Embedding`)
  answers `GetVersion` but blocks on anything window-related under Wine. The
  server therefore starts `MathcadPrime.exe` normally, waits for the main
  window, then attaches. If Mathcad is already running, `CoCreateInstance`
  attaches to it (no second process).
* **Aliases only for COM values.** `SetRealValue` / `OutputGetValue` and friends
  address Input/Output control regions by alias. A normal worksheet has none
  (every `.mcdx` checked in this prefix reports 0 inputs / 0 outputs), so
  arbitrary region results are not reachable through COM. Reading those means
  parsing the `.mcdx` package (`mathcad/worksheet.xml` + `mathcad/result.xml`)
  with the `mathcad_mcdx_*` tools.
* **Quit vs kill.** `Application.Quit()` does not close Mathcad while a client
  still holds an automation connection, and letting the proxy drop afterwards
  faults Wine's marshaller. `mathcad_quit` therefore closes the worksheets with
  the requested save option, then posts `WM_CLOSE` to the main window (clean
  exit lets a later launch register COM again), and only force-kills the
  process tree if it does not exit. `mathcad_kill` skips the worksheet
  handling and always force-terminates.
* **Paths.** Linux paths are mapped to `Z:\...` automatically.
* **stdout is the protocol.** Diagnostics go to stderr. `Console.InputEncoding`
  throws under Wine with piped stdio, so the server wraps the raw streams in
  UTF-8 itself.
