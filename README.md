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
| `mathcad_quit` | close every worksheet with the save option, request clean exit, force-kill only if needed |
| `mathcad_kill` | force-terminate Mathcad (process tree) |
| `mathcad_visible` | get or set `Application.Visible` (`{visible?: bool}`) |
| `mathcad_active_worksheet` | info about `Application.ActiveWorksheet` (or `{"active":null}`) |
| `mathcad_close_all` | `Application.CloseAll(save)` |
| `mathcad_open` | open a worksheet, or create a new one (empty path) |
| `mathcad_open_ex` | open with `OpenEx` + `WorksheetReadonlyOptions` (see below) |
| `mathcad_list_worksheets` | index, name, title, full path, modified/readOnly, working dir, tab name, closing prompt, displayed path, calculation timeout |
| `mathcad_activate` | bring a worksheet forward |
| `mathcad_close` | close one worksheet (`save`, `prompt`, `discard`) |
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

* `index` — **0-based** (`Worksheets.Item(0)` is the first sheet; default `1`
  when omitted, for compatibility with the original tools), or
* `worksheet` — a worksheet name or full path, matched case-insensitively
  against `Name` and `FullName`. Linux paths are mapped to `Z:\...` before
  comparison, so `/tmp/x/foo.mcdx` matches `Z:\tmp\x\foo.mcdx`.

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
* `mathcad_quit` closes worksheets with the requested save option, then posts
  `WM_CLOSE` to the main window so Mathcad can unregister COM cleanly; only if
  it has not exited after ~20 s does it force-kill the process tree.
* COM exceptions never crash the server: tool calls return `isError: true`
  with the exception message.
* **Per-call COM timeout is not implemented.** A COM call that hangs inside
  Mathcad can still block the stdio loop until Mathcad answers or the client
  kills the server. `mathcad_set_values` exposes `timeout_seconds` to
  `ValuesSetter.SetValues` (-1 = indefinite, default), and worksheets have
  `DefaultCalculationTimeout`, but there is no worker-thread timeout wrapper
  around arbitrary COM calls.
* **Matrix late binding:** the Matrix proxy's COM type info trips the C#
  dynamic binder under Wine (`TYPE_E_ELEMENTNOTFOUND` in
  `ITypeInfo.GetFuncDesc`), so matrix property/method calls use reflection
  `InvokeMember` on the COM object instead of `dynamic`. All other objects use
  normal dynamic dispatch.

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
copies that to scratch files under `/tmp/mcp-test/`. Result of the last run
(39 tools, 0 failures):

```
tools/list              39 tools, all schemas parse
mcdx_info               entries, core, calculation, 15 regions, 14 results (Mathcad stopped)
mcdx_regions            15 regions; T(t) render, text, t_max label, xyPlot parsed
mcdx_results            14 resultData: values, engineErrors, trace, region refs
launch                  ok, 12.0.0.1, 5.1 s
subscribe_events        ok, return_code 0
open copy               index 1, name drive-copy, working dir + timeout exposed
worksheet name/path     inputs/activate by name and path ok; unknown name isError
recalculate/inputs      ok, 0 aliases
set/get missing alias   set return_code 1, get error_code 1
matrix missing alias    set_matrix return_code 1 (2x2); get/get_input/get_as error_code 1, matrix null
set_values missing      count 4, all return_code 1 (real/string/sexpr/matrix)
visible                 get true, false -> false, true -> true
active_worksheet        index 1, active true
set_calculation_timeout seconds 60
open_ex                 options all 0, index 2
save_as                 ok, file written
events_poll             count 2: OnWorksheetRenamed + OnWorksheetSaved
unsubscribe_events      ok, 0 failures
close / close_all       ok
quit                    ok, graceful or forced_kill reported
relaunch after quit     ok; external window close detected; stale RCW reattached ok
final status            running false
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
