// MathcadMcp — MCP (stdio, JSON-RPC 2.0) server that drives Mathcad Prime through
// its COM automation server (ProgID MathcadPrime.Application).
//
// Runs as a Windows .NET 8 console app inside a Wine prefix (launched by the
// bin/mathcad-mcp wrapper), so COM activation, path mapping and the Mathcad
// process live in the same Wine session. Compiles on Linux with
// EnableWindowsTargeting; the install directory can be overridden with
// MATHCAD_INSTALL_DIR.
//
// Protocol: newline-delimited JSON on stdin/stdout, one message per line.
// Everything diagnostic goes to stderr so stdout stays a clean MCP stream.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MathcadMcp;

internal static class Program
{
    private const string DefaultInstallDir = @"C:\Program Files\PTC\Mathcad Prime 12.0.0.1";

    private static readonly string InstallDir =
        Environment.GetEnvironmentVariable("MATHCAD_INSTALL_DIR") ?? DefaultInstallDir;

    private static readonly string ExePath = Path.Combine(InstallDir, "MathcadPrime.exe");

    private static dynamic? _app;

    private static StreamReader _in = null!;
    private static StreamWriter _out = null!;

    // ---------------------------------------------------------------- plumbing

    private static void Log(string msg) => Console.Error.WriteLine("[mathcad-mcp] " + msg);

    private static void Send(JsonNode message)
    {
        _out.WriteLine(message.ToJsonString());
        _out.Flush();
    }

    private static void SendResult(JsonNode? id, JsonNode result) =>
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["result"] = result
        });

    private static void SendError(JsonNode? id, int code, string message) =>
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        });

    private static int Main()
    {
        // Console.InputEncoding/OutputEncoding throw under Wine when stdio is a
        // pipe; take the raw streams and wrap them in UTF-8 ourselves.
        var utf8 = new UTF8Encoding(false);
        _in = new StreamReader(Console.OpenStandardInput(), utf8);
        _out = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };

        string? line;
        while ((line = _in.ReadLine()) != null)
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            JsonNode? request;
            try
            {
                request = JsonNode.Parse(line);
            }
            catch (Exception ex)
            {
                Log("unparseable line: " + ex.Message);
                continue;
            }

            var method = request?["method"]?.GetValue<string>();
            var id = request?["id"];
            if (method == null || id == null)
            {
                // Notification (notifications/initialized, cancelled, ...): no reply.
                continue;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                        HandleInitialize(id, request?["params"]);
                        break;
                    case "ping":
                        SendResult(id, new JsonObject());
                        break;
                    case "tools/list":
                        SendResult(id, new JsonObject { ["tools"] = ToolCatalog() });
                        break;
                    case "tools/call":
                        HandleToolCall(id, request?["params"]);
                        break;
                    case "resources/list":
                        SendResult(id, new JsonObject { ["resources"] = new JsonArray() });
                        break;
                    case "prompts/list":
                        SendResult(id, new JsonObject { ["prompts"] = new JsonArray() });
                        break;
                    default:
                        SendError(id, -32601, "method not found: " + method);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log("handler failed: " + ex);
                SendError(id, -32603, ex.Message);
            }
        }

        return 0;
    }

    private static void HandleInitialize(JsonNode? id, JsonNode? param)
    {
        var requested = param?["protocolVersion"]?.GetValue<string>();
        var version = string.IsNullOrEmpty(requested) ? "2024-11-05" : requested;

        SendResult(id, new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "mathcad-mcp",
                ["version"] = "0.1.0"
            }
        });
    }

    private static void HandleToolCall(JsonNode? id, JsonNode? param)
    {
        var name = param?["name"]?.GetValue<string>() ?? "";
        var args = param?["arguments"] as JsonObject ?? new JsonObject();

        string text;
        bool isError = false;
        try
        {
            text = CallTool(name, args);
        }
        catch (Exception ex)
        {
            text = ex is ToolException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            isError = true;
        }

        SendResult(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }),
            ["isError"] = isError
        });
    }

    // ---------------------------------------------------------------- COM glue

    private static dynamic App()
    {
        if (_app != null)
        {
            return _app;
        }

        var type = Type.GetTypeFromProgID("MathcadPrime.Application");
        if (type == null)
        {
            throw new ToolException("MathcadPrime.Application ProgID is not registered in this prefix");
        }

        _app = Activator.CreateInstance(type)
               ?? throw new ToolException("COM activation of MathcadPrime.Application returned null");
        return _app;
    }

    private static void ReleaseApp()
    {
        if (_app == null)
        {
            return;
        }
        // Dropping the RCW and letting the finalizer release it is what actually
        // drops the last automation connection; FinalReleaseComObject here makes
        // Wine fault once the server has shut its side down.
        _app = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static bool ProcsRunning()
    {
        try
        {
            return Process.GetProcessesByName("MathcadPrime").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static dynamic WorksheetAt(int index)
    {
        dynamic app = App();
        dynamic? sheets = app.Worksheets;
        int count = (int)sheets.Count;
        // Worksheets.Item is 0-based.
        if (index < 0 || index >= count)
        {
            throw new ToolException($"worksheet index {index} out of range (0..{count - 1})");
        }
        return sheets.Item(index);
    }

    private static string ToWinPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }
        if (path.Length >= 2 && path[1] == ':')
        {
            return path;
        }
        if (path.StartsWith('/'))
        {
            return "Z:" + path.Replace('/', '\\');
        }
        return path;
    }

    private static JsonObject WorksheetInfo(dynamic ws, int index)
    {
        string name = "", fullName = "", title = "";
        bool modified = false, readOnly = false;
        try { name = ws.Name ?? ""; } catch { }
        try { fullName = ws.FullName ?? ""; } catch { }
        try { title = ws.GetTitle() ?? ""; } catch { }
        try { modified = (bool)ws.Modified; } catch { }
        try { readOnly = (bool)ws.IsReadOnly; } catch { }

        return new JsonObject
        {
            ["index"] = index,
            ["name"] = name,
            ["title"] = title,
            ["fullName"] = fullName,
            ["modified"] = modified,
            ["readOnly"] = readOnly
        };
    }

    // ---------------------------------------------------------------- tools

    private static string CallTool(string name, JsonObject args)
    {
        switch (name)
        {
            case "mathcad_status":
                return Json(StatusSnapshot());

            case "mathcad_launch":
                return Json(Launch(IntArg(args, "timeout_seconds", 120)));

            case "mathcad_open":
                return Json(OpenWorksheet(StrArg(args, "path")));

            case "mathcad_list_worksheets":
                return Json(ListWorksheets());

            case "mathcad_activate":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.Activate();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_close":
            {
                int index = IntArg(args, "index", 1);
                int save = SaveOptionValue(StrArg(args, "save") ?? "discard");
                var ws = WorksheetAt(index);
                ws.Close(save);
                return Json(new JsonObject { ["ok"] = true, ["closed"] = index });
            }

            case "mathcad_save":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.Save();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_save_as":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string path = ToWinPath(StrArg(args, "path") ?? throw new ToolException("path is required"));
                ws.SaveAs(path);
                return Json(new JsonObject { ["ok"] = true, ["path"] = path });
            }

            case "mathcad_recalculate":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.Synchronize();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_pause":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.PauseCalculation();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_resume":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.ResumeCalculation();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_set_title":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                ws.SetTitle(StrArg(args, "title") ?? "");
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_inputs":
                return Json(Aliases(WorksheetAt(IntArg(args, "index", 1)), true));

            case "mathcad_outputs":
                return Json(Aliases(WorksheetAt(IntArg(args, "index", 1)), false));

            case "mathcad_set_value":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                double value = DoubleArg(args, "value");
                string units = StrArg(args, "units") ?? "";
                int rc = (int)ws.SetRealValue(alias, value, units);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_value":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                dynamic? result = ws.OutputGetValue(alias);
                return Json(GetValueInfo(result));
            }

            case "mathcad_get_input_value":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                dynamic? result = ws.InputGetValue(alias);
                return Json(GetValueInfo(result));
            }

            case "mathcad_set_string":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                string value = StrArg(args, "value") ?? "";
                int rc = (int)ws.SetStringValue(alias, value);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_string":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                string value = ws.OutputGetStringValue(alias) ?? "";
                return Json(new JsonObject { ["value"] = value });
            }

            case "mathcad_set_sexpr":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                string expr = StrArg(args, "expr") ?? "";
                int rc = (int)ws.SetSExprValue(alias, expr);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_sexpr":
            {
                var ws = WorksheetAt(IntArg(args, "index", 1));
                string alias = StrArg(args, "alias") ?? throw new ToolException("alias is required");
                string value = ws.OutputGetSExprValue(alias) ?? "";
                return Json(new JsonObject { ["value"] = value });
            }

            case "mathcad_quit":
            {
                if (!ProcsRunning())
                {
                    return Json(new JsonObject { ["ok"] = true, ["was_running"] = false });
                }
                // Application.Quit alone never closes the app while this process
                // holds the automation connection, and the proxy disconnect that
                // follows faults Wine's COM marshaller. Close each worksheet with
                // the requested save option, then terminate the process tree.
                int saveOption = SaveOptionValue(StrArg(args, "save") ?? "discard");
                int closed = 0, failed = 0;
                dynamic app = App();
                int count = (int)app.Worksheets.Count;
                for (int i = count - 1; i >= 0; i--)
                {
                    try
                    {
                        dynamic ws = app.Worksheets.Item(i);
                        if (ws != null)
                        {
                            ws.Close(saveOption);
                            closed++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"close of worksheet {i} failed: {ex.Message}");
                        failed++;
                    }
                }

                _app = null;
                foreach (var p in Process.GetProcessesByName("MathcadPrime"))
                {
                    try { p.Kill(entireProcessTree: true); }
                    catch (Exception ex) { Log("kill failed for pid " + p.Id + ": " + ex.Message); }
                }
                for (int i = 0; i < 10 && ProcsRunning(); i++)
                {
                    Thread.Sleep(300);
                }

                return Json(new JsonObject
                {
                    ["ok"] = !ProcsRunning(),
                    ["was_running"] = true,
                    ["closed"] = closed,
                    ["close_failures"] = failed
                });
            }

            case "mathcad_kill":
            {
                var procs = Process.GetProcessesByName("MathcadPrime");
                int killed = 0;
                foreach (var p in procs)
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        killed++;
                    }
                    catch (Exception ex)
                    {
                        Log("kill failed for pid " + p.Id + ": " + ex.Message);
                    }
                }
                for (int i = 0; i < 10 && ProcsRunning(); i++)
                {
                    Thread.Sleep(300);
                }
                return Json(new JsonObject
                {
                    ["ok"] = !ProcsRunning(),
                    ["killed"] = killed
                });
            }

            default:
                throw new ToolException("unknown tool: " + name);
        }
    }

    private static JsonObject StatusSnapshot()
    {
        var procs = Process.GetProcessesByName("MathcadPrime");
        if (procs.Length == 0)
        {
            return new JsonObject { ["running"] = false };
        }

        int pid = procs[0].Id;
        try
        {
            dynamic app = App();
            string version = app.GetVersion() ?? "";
            int count = 0;
            try { count = (int)app.Worksheets.Count; } catch { }
            return new JsonObject
            {
                ["running"] = true,
                ["pid"] = pid,
                ["version"] = version,
                ["worksheets"] = count
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["running"] = true,
                ["pid"] = pid,
                ["com_error"] = ex.Message
            };
        }
    }

    private static JsonObject Launch(int timeoutSeconds)
    {
        bool started = false;

        if (!ProcsRunning())
        {
            if (!File.Exists(ExePath))
            {
                throw new ToolException("MathcadPrime.exe not found at " + ExePath);
            }

            // Run the apphost, not `dotnet.exe MathcadPrime.dll`: native pieces
            // (symbolic engine) resolve paths relative to the process EXE.
            var psi = new ProcessStartInfo(ExePath)
            {
                WorkingDirectory = InstallDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var child = Process.Start(psi) ?? throw new ToolException("failed to start MathcadPrime.exe");
            child.OutputDataReceived += (_, _) => { };
            child.ErrorDataReceived += (_, _) => { };
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            started = true;
            Log("started MathcadPrime.exe pid " + child.Id);
        }

        bool windowed = false;
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var p in Process.GetProcessesByName("MathcadPrime"))
            {
                try
                {
                    p.Refresh();
                    var title = p.MainWindowTitle;
                    if (!string.IsNullOrEmpty(title) &&
                        title.IndexOf("Mathcad", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        windowed = true;
                        break;
                    }
                }
                catch
                {
                    // process vanished; loop re-enumerates
                }
            }

            if (windowed)
            {
                break;
            }
            Thread.Sleep(1000);
        }

        if (!windowed)
        {
            throw new ToolException("timed out waiting for the Mathcad window after " + timeoutSeconds + "s");
        }

        // The window exists before COM is ready; poll until the object answers.
        string? lastError = null;
        for (int i = 0; i < 30; i++)
        {
            try
            {
                dynamic app = App();
                string version = app.GetVersion() ?? "";
                int count = 0;
                try { count = (int)app.Worksheets.Count; } catch { }
                return new JsonObject
                {
                    ["ok"] = true,
                    ["started"] = started,
                    ["version"] = version,
                    ["worksheets"] = count
                };
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                ReleaseApp();
                Thread.Sleep(1000);
            }
        }

        throw new ToolException("Mathcad window is up but COM did not answer: " + lastError);
    }

    private static JsonObject OpenWorksheet(string? path)
    {
        dynamic app = App();
        string target = string.IsNullOrEmpty(path) ? "" : ToWinPath(path);
        dynamic? ws = app.Open(target);
        if (ws == null)
        {
            throw new ToolException("Open returned null for " + (target.Length == 0 ? "<new>" : target));
        }

        int count = (int)app.Worksheets.Count;
        string fullName = "";
        try { fullName = ws.FullName ?? ""; } catch { }

        int index = count - 1;
        for (int i = 0; i < count; i++)
        {
            try
            {
                dynamic candidate = app.Worksheets.Item(i);
                if (candidate != null && string.Equals((string)candidate.FullName, fullName, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            catch
            {
                // skip unreadable slot
            }
        }

        return WorksheetInfo(ws, index);
    }

    private static JsonArray ListWorksheets()
    {
        dynamic app = App();
        dynamic sheets = app.Worksheets;
        int count = (int)sheets.Count;
        var list = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            dynamic ws = sheets.Item(i);
            list.Add(WorksheetInfo(ws, i));
        }
        return list;
    }

    private static JsonObject Aliases(dynamic ws, bool inputs)
    {
        dynamic collection = inputs ? ws.Inputs : ws.Outputs;
        int count = (int)collection.Count;
        var names = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            try { names.Add((string)collection.GetAliasByIndex(i) ?? ""); }
            catch { names.Add(""); }
        }
        return new JsonObject
        {
            ["count"] = count,
            ["aliases"] = names
        };
    }

    private static JsonObject GetValueInfo(dynamic? result)
    {
        if (result == null)
        {
            return new JsonObject { ["error"] = "no result (null)" };
        }

        var info = new JsonObject();
        try { info["error_code"] = (int)result.ErrorCode; } catch { }
        try { info["result_type"] = (int)result.ResultType; } catch { }
        try { info["real"] = Number((double)result.RealResult); } catch { }
        try { info["units"] = (string)result.Units ?? ""; } catch { }
        try
        {
            string? s = result.StringResult;
            if (!string.IsNullOrEmpty(s)) info["string"] = s;
        }
        catch { }
        return info;
    }

    // ---------------------------------------------------------------- args

    private static string? StrArg(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return null;
        }
        return node.GetValue<string>();
    }

    private static int IntArg(JsonObject args, string key, int def)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return def;
        }
        if (node is JsonValue v && v.TryGetValue<int>(out var i))
        {
            return i;
        }
        return int.Parse(node.ToString());
    }

    private static double DoubleArg(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            throw new ToolException(key + " is required");
        }
        if (node is JsonValue v && v.TryGetValue<double>(out var d))
        {
            return d;
        }
        return double.Parse(node.ToString(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int SaveOptionValue(string save) => save.ToLowerInvariant() switch
    {
        "save" or "savechanges" or "0" => 0,
        "prompt" or "prompttosave" or "1" => 1,
        "discard" or "discardchanges" or "2" => 2,
        _ => throw new ToolException("save must be save, prompt or discard")
    };

    private static JsonNode Number(double value) =>
        double.IsFinite(value)
            ? JsonValue.Create(value)!
            : JsonValue.Create(value.ToString(System.Globalization.CultureInfo.InvariantCulture))!;

    private static string Json(JsonNode node) => node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    // ---------------------------------------------------------------- catalog

    private static JsonArray ToolCatalog()
    {
        var catalog = new JsonArray();
        foreach (var (name, description, schema) in ToolDefs)
        {
            catalog.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = JsonNode.Parse(schema)
            });
        }
        return catalog;
    }

    private static readonly (string name, string description, string schema)[] ToolDefs =
    {
        ("mathcad_status",
         "Report whether Mathcad Prime is running and, if so, its version and open worksheet count.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_launch",
         "Start Mathcad Prime (GUI) if it is not running, wait for the main window, then attach over COM.",
         """{"type":"object","properties":{"timeout_seconds":{"type":"integer","description":"seconds to wait for the main window (default 120)"}}}"""),
        ("mathcad_open",
         "Open a worksheet (.mcdx/.mctx) or create a new one when path is empty. Linux paths are mapped to Z:\\ automatically.",
         """{"type":"object","properties":{"path":{"type":"string","description":"worksheet path; omit or empty for a new untitled worksheet"}}}"""),
        ("mathcad_list_worksheets",
         "List open worksheets with index, name, title, full path, modified and read-only state.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_activate",
         "Bring a worksheet to the front.",
         """{"type":"object","properties":{"index":{"type":"integer","description":"0-based worksheet index (see mathcad_list_worksheets)"}},"required":["index"]}"""),
        ("mathcad_close",
         "Close a worksheet. save = save | prompt | discard (default discard).",
         """{"type":"object","properties":{"index":{"type":"integer"},"save":{"type":"string","enum":["save","prompt","discard"]}},"required":["index"]}"""),
        ("mathcad_save",
         "Save a worksheet in place.",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_save_as",
         "Save a worksheet under a new path (.mcdx or .mctx).",
         """{"type":"object","properties":{"index":{"type":"integer"},"path":{"type":"string"}},"required":["index","path"]}"""),
        ("mathcad_recalculate",
         "Recalculate the whole worksheet (Worksheet.Synchronize).",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_pause",
         "Pause calculation of a worksheet.",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_resume",
         "Resume calculation of a worksheet.",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_set_title",
         "Set the worksheet title.",
         """{"type":"object","properties":{"index":{"type":"integer"},"title":{"type":"string"}},"required":["index","title"]}"""),
        ("mathcad_inputs",
         "List the input-control aliases defined in a worksheet.",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_outputs",
         "List the output-control aliases defined in a worksheet.",
         """{"type":"object","properties":{"index":{"type":"integer"}},"required":["index"]}"""),
        ("mathcad_set_value",
         "Set a numeric value (and optional units) on an input control by alias. Needs an Input Control region in the worksheet.",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"},"value":{"type":"number"},"units":{"type":"string"}},"required":["index","alias","value"]}"""),
        ("mathcad_get_value",
         "Read an output control by alias (OutputGetValue: real / string / matrix, units, error code).",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"}},"required":["index","alias"]}"""),
        ("mathcad_get_input_value",
         "Read an input control by alias (InputGetValue).",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"}},"required":["index","alias"]}"""),
        ("mathcad_set_string",
         "Set a string value on an input control by alias.",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"},"value":{"type":"string"}},"required":["index","alias","value"]}"""),
        ("mathcad_get_string",
         "Read an output control string by alias.",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"}},"required":["index","alias"]}"""),
        ("mathcad_set_sexpr",
         "Set an S-expression value on an input control by alias.",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"},"expr":{"type":"string"}},"required":["index","alias","expr"]}"""),
        ("mathcad_get_sexpr",
         "Read an output control S-expression by alias.",
         """{"type":"object","properties":{"index":{"type":"integer"},"alias":{"type":"string"}},"required":["index","alias"]}"""),
        ("mathcad_quit",
         "Close every open worksheet with the given save option, then shut Mathcad Prime down. Equivalent to mathcad_kill once the worksheets are dealt with.",
         """{"type":"object","properties":{"save":{"type":"string","enum":["save","prompt","discard"]}}}"""),
        ("mathcad_kill",
         "Force-terminate Mathcad Prime and every process it started. Unsaved work in any open worksheet is lost.",
         """{"type":"object","properties":{}}"""),
    };

    private sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message)
        {
        }
    }
}
