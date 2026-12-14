# mathcad-mcp

MCP server that drives **Mathcad Prime 12** through its COM automation server.

It runs as a Windows .NET 8 console app inside a Wine prefix, so it shares the
prefix, the COM registration (`MathcadPrime.Application`) and the Mathcad
process with the rest of the tooling around it. The MCP client on the Linux
side just spawns `bin/mathcad-mcp`; JSON-RPC goes over stdio.

`$MATHCAD_HOME` below stands for whatever directory holds your Mathcad tooling
(`bin/` launchers, `wineprefix/`, logs). Adjust it to your layout; nothing in
the code assumes a particular one.

```
client (opencode / Claude Desktop)
  └─ $MATHCAD_HOME/bin/mathcad-mcp         # wine dotnet.exe MathcadMcp.dll
       └─ COM: MathcadPrime.Application        # MathcadPrime.exe (GUI, already running or launched here)
```

## Why COM and not Ptc.Core

`Ptc.Core.dll` is the app's own support library (settings, schemas, WPF helpers,
licensing) and is loaded *inside* `MathcadPrime.exe`; it is not an automation
entry point. The driving surface is the COM server that ships next to it —
`Ptc.MathcadPrime.Automation.dll`, ProgID `MathcadPrime.Application`,
CLSID `{A00E8B95-D415-433F-A04E-D298A54A7BB7}`, LocalServer32
`MathcadPrime.exe`. That is what this server talks to.

## Tools

| tool | does |
| --- | --- |
| `mathcad_status` | running?, pid, version, open worksheet count |
| `mathcad_launch` | start Mathcad (GUI) if needed, wait for the main window, attach |
| `mathcad_open` | open a worksheet, or create a new one (empty path) |
| `mathcad_list_worksheets` | index, name, title, full path, modified, read-only |
| `mathcad_activate` | bring a worksheet forward |
| `mathcad_close` | close one worksheet (`save`, `prompt`, `discard`) |
| `mathcad_save` / `mathcad_save_as` | save in place / under a new path |
| `mathcad_recalculate` | `Worksheet.Synchronize()` — full recalculation |
| `mathcad_pause` / `mathcad_resume` | pause / resume calculation |
| `mathcad_set_title` | set the worksheet title |
| `mathcad_inputs` / `mathcad_outputs` | list Input/Output-control aliases |
| `mathcad_set_value` / `mathcad_get_value` | numeric value on an input / from an output by alias |
| `mathcad_get_input_value` | read an input by alias |
| `mathcad_set_string` / `mathcad_get_string` | string value by alias |
| `mathcad_set_sexpr` / `mathcad_get_sexpr` | S-expression value by alias |
| `mathcad_quit` | close every worksheet with the save option, then terminate Mathcad |
| `mathcad_kill` | force-terminate Mathcad (process tree) |

Worksheet indices are **0-based** (`Worksheets.Item(0)` is the first sheet).

## Build and install

```sh
dotnet build -c Release MathcadMcp.csproj
cp bin/Release/net8.0-windows/* \
   $MATHCAD_HOME/wineprefix/drive_c/Program\ Files/mathcad-mcp/
```

`$MATHCAD_HOME/bin/mathcad-mcp` is the launcher:

```sh
. "$MATHCAD_HOME/bin/_wine_env"
_mc_ovr='msvcp140,msvcp140_1,msvcp140_2,vcruntime140,vcruntime140_1,concrt140=n,b;xpsprint=n,b'
export WINEDLLOVERRIDES="${WINEDLLOVERRIDES:+$WINEDLLOVERRIDES;}$_mc_ovr"
exec wine "C:\Program Files\dotnet\dotnet.exe" "C:\Program Files\mathcad-mcp\MathcadMcp.dll" "$@"
```

Client config (opencode):

```json
{
  "mcp": {
    "mathcad": {
      "type": "local",
      "command": ["/absolute/path/to/bin/mathcad-mcp"],
      "enabled": true
    }
  }
}
```

MCP clients do not expand `~` or environment variables in `command`, so give it
the absolute path of the launcher.

Claude Desktop uses `"mcpServers": { "mathcad": { "command": "...", "args": [] } }`.

## Verified end to end (Wine 11.23, Prime 12.0.0.1)

`tools/drive.py` walks the whole surface through stdio. Result of the last run:

```
status(before)          {"running":false}
launch                  {"ok":true,"started":true,"version":"12.0.0.1","worksheets":1}   5.1 s
list                    [{"index":0,"name":"Untitled",...}]
open /tmp/.../test.mcdx {"index":1,"name":"test","fullName":"Z:\\tmp\\...\\test.mcdx"}  1.1 s
recalculate             {"ok":true}
inputs / outputs        {"count":0,"aliases":[]}
set_value (no alias)    {"ok":false,"return_code":1}
get_value (no alias)    {"error_code":1,"result_type":0,"real":"NaN"}
save_as                 {"ok":true,"path":"Z:\\tmp\\mcp-test\\out.mcdx"}   # file written
close                   {"ok":true,"closed":1}
quit                    {"ok":true,"closed":1,"close_failures":0}
status(final)           {"running":false}
```

## Behaviour worth knowing

* **Launch is GUI-first.** Starting Mathcad purely through COM (`-Embedding`)
  answers `GetVersion` but blocks on anything window-related under Wine. The
  server therefore starts `MathcadPrime.exe` normally, waits for the main
  window, then attaches. If Mathcad is already running, `CoCreateInstance`
  attaches to it (no second process).
* **Aliases only.** `SetRealValue` / `OutputGetValue` and friends address
  Input/Output control regions by alias. A normal worksheet has none (every
  `.mcdx` checked in this prefix reports 0 inputs / 0 outputs), so arbitrary
  region results are not reachable through COM. Reading those means parsing the
  `.mcdx` package (`mathcad/worksheet.xml` + `mathcad/result.xml`) — the
  decompiled `Ptc.Core` schema classes in the sibling `ptc-core` repo cover
  exactly that format.
* **Quit vs kill.** `Application.Quit()` does not close Mathcad while a client
  still holds an automation connection, and letting the proxy drop afterwards
  faults Wine's marshaller. `mathcad_quit` therefore closes the worksheets with
  the requested save option and then terminates the process tree; `mathcad_kill`
  skips the worksheet handling.
* **Paths.** Linux paths are mapped to `Z:\...` automatically.
* **stdout is the protocol.** Diagnostics go to stderr. `Console.InputEncoding`
  throws under Wine with piped stdio, so the server wraps the raw streams in
  UTF-8 itself.
