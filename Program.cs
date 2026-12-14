// MathcadMcp — MCP (stdio, JSON-RPC 2.0) server that drives Mathcad Prime through
// its COM automation server (ProgID MathcadPrime.Application), plus a direct
// .mcdx/.mctx package reader that needs no running Mathcad.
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
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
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
    private static MathcadEventSink? _eventSink;
    private static bool _eventsSubscribed;

    private static readonly Dictionary<string, int> ReadonlyOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileLocationHistoryDisabled"] = 0,
        ["OperationsWithEnabledStateGeneration"] = 1,
        ["RequestToUpdateInputsEnabled"] = 2,
        ["CaseInsensitiveAliasComparisonEnabled"] = 3
    };

    private static readonly int[] EventCodes =
    {
        0, 1, 2, 3, 4, 5, 6, 7, 100
    };

    private static StreamReader _in = null!;
    private static StreamWriter _out = null!;

    private const uint WM_CLOSE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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
                ["version"] = "0.2.0"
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
        if (!ProcsRunning())
        {
            _app = null;
            _eventsSubscribed = false;
            throw new ToolException("Mathcad Prime is not running; call mathcad_launch first");
        }

        if (_app != null)
        {
            try
            {
                _ = (string)_app.GetVersion();
                return _app;
            }
            catch (Exception ex)
            {
                // Process restarted or the RCW dropped its connection: recreate.
                Log("cached COM application is stale (" + ex.Message + "); reattaching");
                _app = null;
                _eventsSubscribed = false;
            }
        }

        var type = Type.GetTypeFromProgID("MathcadPrime.Application");
        if (type == null)
        {
            throw new ToolException("MathcadPrime.Application ProgID is not registered in this prefix");
        }

        Exception? last = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                dynamic? created = Activator.CreateInstance(type);
                if (created == null)
                {
                    throw new ToolException("COM activation of MathcadPrime.Application returned null");
                }
                _ = (string)created.GetVersion();
                _app = created;
                return _app;
            }
            catch (Exception ex)
            {
                last = ex;
                _app = null;
                if (!ProcsRunning())
                {
                    break;
                }
                Thread.Sleep(300);
            }
        }

        throw new ToolException("failed to attach to MathcadPrime.Application: " + last?.Message);
    }

    private static void ReleaseApp()
    {
        // Dropping the RCW and letting the finalizer release it is what actually
        // drops the last automation connection; FinalReleaseComObject here makes
        // Wine fault once the server has shut its side down.
        _app = null;
        _eventsSubscribed = false;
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

    private static (dynamic ws, int index) ResolveWorksheet(JsonObject args)
    {
        dynamic app = App();
        dynamic sheets = app.Worksheets;
        int count = (int)sheets.Count;

        string? byName = StrArg(args, "worksheet");
        if (!string.IsNullOrEmpty(byName))
        {
            string win = ToWinPath(byName);
            string rawBase = BaseName(byName);
            string rawStem = StripExtension(rawBase);
            var names = new List<string>();
            for (int i = 0; i < count; i++)
            {
                dynamic ws = sheets.Item(i);
                string name = "", full = "";
                try { name = ws.Name ?? ""; } catch { }
                try { full = ws.FullName ?? ""; } catch { }
                names.Add(name.Length > 0 ? name : full);
                string fullBase = BaseName(full);
                string fullStem = StripExtension(fullBase);
                if (string.Equals(name, byName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(full, byName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(full, win, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, rawStem, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fullStem, rawStem, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fullBase, rawBase, StringComparison.OrdinalIgnoreCase))
                {
                    return (ws, i);
                }
            }
            throw new ToolException(
                "no open worksheet matches '" + byName + "' (open: " + string.Join(", ", names) + ")");
        }

        int index = IntArg(args, "index", 1);
        if (index < 0 || index >= count)
        {
            throw new ToolException($"worksheet index {index} out of range (0..{count - 1})");
        }
        dynamic sheet = sheets.Item(index);
        if (sheet == null)
        {
            throw new ToolException("worksheet at index " + index + " returned null");
        }
        return (sheet, index);
    }

    private static dynamic WorksheetAt(JsonObject args) => ResolveWorksheet(args).ws;

    private static string BaseName(string path) =>
        path.Replace('\\', '/').TrimEnd('/').Split('/').LastOrDefault() ?? path;

    private static string StripExtension(string name)
    {
        int dot = name.LastIndexOf('.');
        return dot > 0 ? name.Substring(0, dot) : name;
    }

    private static int IndexOfWorksheet(dynamic app, dynamic ws, int fallback)
    {
        string full = "", name = "";
        try { full = ws.FullName ?? ""; } catch { }
        try { name = ws.Name ?? ""; } catch { }
        try
        {
            dynamic sheets = app.Worksheets;
            int count = (int)sheets.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic candidate = sheets.Item(i);
                    if (candidate == null)
                    {
                        continue;
                    }
                    string cf = "", cn = "";
                    try { cf = candidate.FullName ?? ""; } catch { }
                    try { cn = candidate.Name ?? ""; } catch { }
                    if (full.Length > 0 && string.Equals(cf, full, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                    if (full.Length == 0 && name.Length > 0 &&
                        string.Equals(cn, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
                catch
                {
                    // skip unreadable slot
                }
            }
        }
        catch
        {
            // fall through to fallback
        }
        return fallback;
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

        var info = new JsonObject
        {
            ["index"] = index,
            ["name"] = name,
            ["title"] = title,
            ["fullName"] = fullName,
            ["modified"] = modified,
            ["readOnly"] = readOnly
        };

        try
        {
            string? v = ws.WorksheetWorkingDirectory;
            info["workingDirectory"] = v is null ? null : JsonValue.Create(v);
        }
        catch { }
        try
        {
            string? v = ws.WorksheetTabName;
            info["tabName"] = v is null ? null : JsonValue.Create(v);
        }
        catch { }
        try
        {
            string? v = ws.WorksheetClosingPrompt;
            info["closingPrompt"] = v is null ? null : JsonValue.Create(v);
        }
        catch { }
        try
        {
            string? v = ws.WorksheetDisplayedFilePath;
            info["displayedFilePath"] = v is null ? null : JsonValue.Create(v);
        }
        catch { }
        try
        {
            info["calculationTimeout"] = Convert.ToInt32(ws.DefaultCalculationTimeout);
        }
        catch { }

        return info;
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

            case "mathcad_open_ex":
                return Json(OpenWorksheetEx(args));

            case "mathcad_list_worksheets":
                return Json(ListWorksheets());

            case "mathcad_visible":
                return Json(SetVisible(args));

            case "mathcad_active_worksheet":
                return Json(ActiveWorksheetInfo());

            case "mathcad_close_all":
            {
                int saveOption = SaveOptionValue(StrArg(args, "save") ?? "discard");
                dynamic app = App();
                int before = (int)app.Worksheets.Count;
                app.CloseAll(saveOption);
                int after = (int)app.Worksheets.Count;
                return Json(new JsonObject
                {
                    ["ok"] = true,
                    ["closed"] = before - after,
                    ["remaining"] = after
                });
            }

            case "mathcad_activate":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.Activate();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_close":
            {
                int save = SaveOptionValue(StrArg(args, "save") ?? "discard");
                var (ws, index) = ResolveWorksheet(args);
                ws.Close(save);
                return Json(new JsonObject { ["ok"] = true, ["closed"] = index });
            }

            case "mathcad_save":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.Save();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_save_as":
            {
                var (ws, _) = ResolveWorksheet(args);
                string path = ToWinPath(StrArg(args, "path") ?? throw new ToolException("path is required"));
                ws.SaveAs(path);
                return Json(new JsonObject { ["ok"] = true, ["path"] = path });
            }

            case "mathcad_recalculate":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.Synchronize();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_pause":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.PauseCalculation();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_resume":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.ResumeCalculation();
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_set_title":
            {
                var (ws, _) = ResolveWorksheet(args);
                ws.SetTitle(StrArg(args, "title") ?? "");
                return Json(new JsonObject { ["ok"] = true });
            }

            case "mathcad_set_calculation_timeout":
            {
                var (ws, _) = ResolveWorksheet(args);
                int seconds = IntArgRequired(args, "seconds");
                ws.DefaultCalculationTimeout = seconds;
                int current = Convert.ToInt32(ws.DefaultCalculationTimeout);
                return Json(new JsonObject { ["ok"] = true, ["seconds"] = current });
            }

            case "mathcad_inputs":
                return Json(Aliases(WorksheetAt(args), true));

            case "mathcad_outputs":
                return Json(Aliases(WorksheetAt(args), false));

            case "mathcad_set_value":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                double value = DoubleArg(args, "value");
                string units = StrArg(args, "units") ?? "";
                int rc = (int)ws.SetRealValue(alias, value, units);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_value":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                dynamic? result = ws.OutputGetValue(alias);
                return Json(GetValueInfo(result));
            }

            case "mathcad_get_value_as":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string units = RequiredStr(args, "units");
                dynamic? result = ws.OutputGetRealValueAs(alias, units);
                if (result == null)
                {
                    return Json(new JsonObject { ["error"] = "no result (null)", ["units"] = units });
                }
                var info = new JsonObject { ["units"] = units };
                try { info["error_code"] = Convert.ToInt32(result.ErrorCode); } catch { }
                try { info["real"] = Number((double)result.RealResult); } catch { }
                return Json(info);
            }

            case "mathcad_get_input_value":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                dynamic? result = ws.InputGetValue(alias);
                return Json(GetValueInfo(result));
            }

            case "mathcad_set_string":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string value = StrArg(args, "value") ?? "";
                int rc = (int)ws.SetStringValue(alias, value);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_string":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string value = ws.OutputGetStringValue(alias) ?? "";
                return Json(new JsonObject { ["value"] = value });
            }

            case "mathcad_set_sexpr":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string expr = StrArg(args, "expr") ?? "";
                int rc = (int)ws.SetSExprValue(alias, expr);
                return Json(new JsonObject { ["ok"] = rc == 0, ["return_code"] = rc });
            }

            case "mathcad_get_sexpr":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string value = ws.OutputGetSExprValue(alias) ?? "";
                return Json(new JsonObject { ["value"] = value });
            }

            case "mathcad_set_matrix":
                return Json(SetMatrix(args));

            case "mathcad_get_matrix":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                dynamic? result = ws.OutputGetMatrixValue(alias);
                return Json(MatrixResultInfo(result));
            }

            case "mathcad_get_input_matrix":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                dynamic? result = ws.InputGetMatrixValue(alias);
                return Json(MatrixResultInfo(result));
            }

            case "mathcad_get_matrix_as":
            {
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                string units = RequiredStr(args, "units");
                dynamic? result = ws.OutputGetMatrixValueAs(alias, units);
                var info = MatrixResultInfo(result);
                info["units"] = units;
                return Json(info);
            }

            case "mathcad_set_values":
                return Json(SetValues(args));

            case "mathcad_subscribe_events":
                return Json(SubscribeEvents(args));

            case "mathcad_events_poll":
                return Json(PollEvents(args));

            case "mathcad_mcdx_info":
                return Json(Mcdx.Info(RequiredStr(args, "path")));

            case "mathcad_mcdx_regions":
                return Json(Mcdx.Regions(RequiredStr(args, "path")));

            case "mathcad_mcdx_results":
                return Json(Mcdx.Results(RequiredStr(args, "path")));

            case "mathcad_quit":
            {
                if (!ProcsRunning())
                {
                    _app = null;
                    _eventsSubscribed = false;
                    return Json(new JsonObject { ["ok"] = true, ["was_running"] = false });
                }
                // Application.Quit alone never closes the app while this process
                // holds the automation connection, and the proxy disconnect that
                // follows faults Wine's COM marshaller. Close each worksheet with
                // the requested save option, ask the main window to close with
                // WM_CLOSE (a clean exit lets the next launch register COM again),
                // and only force-kill the process tree if that does not finish.
                int saveOption = SaveOptionValue(StrArg(args, "save") ?? "discard");
                int closed = 0, failed = 0;
                try
                {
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
                }
                catch (Exception ex)
                {
                    Log("mathcad_quit could not close worksheets over COM: " + ex.Message);
                    failed++;
                }

                _app = null;
                _eventsSubscribed = false;
                bool graceful = false;
                foreach (var p in Process.GetProcessesByName("MathcadPrime"))
                {
                    try
                    {
                        p.Refresh();
                        var hwnd = p.MainWindowHandle;
                        if (hwnd != IntPtr.Zero && PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                        {
                            graceful = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("WM_CLOSE failed for pid " + p.Id + ": " + ex.Message);
                    }
                }
                for (int i = 0; i < 100 && ProcsRunning(); i++)
                {
                    Thread.Sleep(200);
                }

                bool forcedKill = false;
                if (ProcsRunning())
                {
                    forcedKill = true;
                    foreach (var p in Process.GetProcessesByName("MathcadPrime"))
                    {
                        try { p.Kill(entireProcessTree: true); }
                        catch (Exception ex) { Log("kill failed for pid " + p.Id + ": " + ex.Message); }
                    }
                    for (int i = 0; i < 10 && ProcsRunning(); i++)
                    {
                        Thread.Sleep(300);
                    }
                }

                return Json(new JsonObject
                {
                    ["ok"] = !ProcsRunning(),
                    ["was_running"] = true,
                    ["closed"] = closed,
                    ["close_failures"] = failed,
                    ["graceful"] = graceful && !forcedKill,
                    ["forced_kill"] = forcedKill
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
                _app = null;
                _eventsSubscribed = false;
                if (_eventSink != null)
                {
                    _eventSink.Enabled = false;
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
            var snapshot = new JsonObject
            {
                ["running"] = true,
                ["pid"] = pid,
                ["version"] = version,
                ["worksheets"] = count
            };
            try { snapshot["visible"] = (bool)app.Visible; } catch { }
            try
            {
                dynamic? active = app.ActiveWorksheet;
                if (active != null)
                {
                    int idx = IndexOfWorksheet(app, active, -1);
                    snapshot["activeWorksheet"] = WorksheetInfo(active, idx);
                }
            }
            catch
            {
                // no active worksheet or Property unavailable
            }
            return snapshot;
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

        // The window exists before COM is ready (and a relaunch after a forced
        // kill can take a while under Wine); poll until the object answers.
        string? lastError = null;
        int comAttempts = Math.Max(60, timeoutSeconds);
        for (int i = 0; i < comAttempts; i++)
        {
            try
            {
                dynamic app = App();
                string version = app.GetVersion() ?? "";
                int count = 0;
                try { count = (int)app.Worksheets.Count; } catch { }
                if (i > 0)
                {
                    Log($"COM answered after {i + 1} attempt(s)");
                }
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
                if (i == 0 || (i + 1) % 10 == 0)
                {
                    Log($"COM attach attempt {i + 1}/{comAttempts} failed: {ex.Message}");
                }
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
        int index = IndexOfWorksheet(app, ws, count - 1);
        return WorksheetInfo(ws, index);
    }

    private static JsonObject OpenWorksheetEx(JsonObject args)
    {
        dynamic app = App();
        string path = StrArg(args, "path") ?? "";
        string target = string.IsNullOrEmpty(path) ? "" : ToWinPath(path);

        dynamic? optionsObj = app.CreateWorksheetReadonlyOptions();
        if (optionsObj == null)
        {
            throw new ToolException("CreateWorksheetReadonlyOptions returned null");
        }

        var optionResults = new JsonObject();
        if (args.TryGetPropertyValue("options", out var optionsNode) && optionsNode is JsonObject opts)
        {
            foreach (var kv in opts)
            {
                int enumValue = ReadonlyOptionNumber(kv.Key);
                object value = ReadonlyOptionValue(kv.Key, kv.Value);
                int rc = Convert.ToInt32(optionsObj.SetOptionValue(enumValue, value));
                optionResults[kv.Key] = rc;
            }
        }

        dynamic? ws = app.OpenEx(target, optionsObj);
        if (ws == null)
        {
            throw new ToolException("OpenEx returned null for " +
                                   (target.Length == 0 ? "<new>" : target));
        }
        int count = (int)app.Worksheets.Count;
        int index = IndexOfWorksheet(app, ws, count - 1);
        var info = WorksheetInfo(ws, index);
        if (optionResults.Count > 0)
        {
            info["optionResults"] = optionResults;
        }
        return info;
    }

    private static JsonObject SetVisible(JsonObject args)
    {
        dynamic app = App();
        bool hasValue = args.TryGetPropertyValue("visible", out var node) && node != null;
        if (hasValue)
        {
            bool visible = BoolArg(args, "visible", true);
            app.Visible = visible;
        }
        bool current = Convert.ToBoolean(app.Visible);
        var result = new JsonObject { ["ok"] = true, ["visible"] = current };
        if (!hasValue)
        {
            result["changed"] = false;
        }
        else
        {
            result["changed"] = true;
        }
        return result;
    }

    private static JsonObject ActiveWorksheetInfo()
    {
        dynamic app = App();
        dynamic? active = null;
        try { active = app.ActiveWorksheet; } catch { }
        if (active == null)
        {
            return new JsonObject { ["active"] = null };
        }
        int idx = IndexOfWorksheet(app, active, -1);
        var info = WorksheetInfo(active, idx);
        info["active"] = true;
        return info;
    }

    private static JsonObject SetMatrix(JsonObject args)
    {
        var ws = WorksheetAt(args);
        string alias = RequiredStr(args, "alias");
        if (!args.TryGetPropertyValue("values", out var valuesNode))
        {
            throw new ToolException("values is required");
        }
        var data = ParseMatrix2D(valuesNode, out int rows, out int cols);
        string units = StrArg(args, "units") ?? "";

        dynamic? matrix = ws.CreateMatrix(rows, cols);
        if (matrix == null)
        {
            throw new ToolException("CreateMatrix returned null");
        }

        object matrixObject = (object)matrix;
        int elementErrors = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int erc;
                try
                {
                    erc = Convert.ToInt32(ComInvoke(matrixObject, "SetMatrixElement", r, c, data[r, c]));
                }
                catch (Exception ex)
                {
                    throw new ToolException($"SetMatrixElement({r},{c}) failed: {ex.Message}");
                }
                if (erc != 0)
                {
                    elementErrors++;
                }
            }
        }

        int rc;
        try
        {
            rc = Convert.ToInt32(ws.SetMatrixValue(alias, matrix, units));
        }
        catch (Exception ex)
        {
            throw new ToolException("SetMatrixValue failed: " + ex.Message);
        }
        return new JsonObject
        {
            ["ok"] = rc == 0 && elementErrors == 0,
            ["return_code"] = rc,
            ["rows"] = rows,
            ["columns"] = cols,
            ["units"] = units,
            ["element_errors"] = elementErrors
        };
    }

    private static JsonObject MatrixResultInfo(dynamic? result)
    {
        if (result == null)
        {
            return new JsonObject { ["error"] = "no result (null)" };
        }

        var info = new JsonObject();
        try { info["error_code"] = Convert.ToInt32(result.ErrorCode); } catch { }
        try
        {
            string? units = result.Units;
            if (units != null)
            {
                info["units"] = units;
            }
        }
        catch { }

        try
        {
            dynamic? matrix = result.MatrixResult;
            if (matrix == null)
            {
                info["matrix"] = null;
            }
            else
            {
                object matrixObject = (object)matrix;
                int rows = (int)Math.Round(Convert.ToDouble(ComGet(matrixObject, "Rows")));
                int cols = (int)Math.Round(Convert.ToDouble(ComGet(matrixObject, "Columns")));
                if (rows <= 0 || cols <= 0)
                {
                    info["matrix"] = null;
                }
                else if (rows > 10000 || cols > 10000 || (long)rows * cols > 10_000_000L)
                {
                    info["matrix_error"] = $"matrix dimensions too large ({rows}x{cols})";
                }
                else
                {
                    info["rows"] = rows;
                    info["columns"] = cols;
                    var values = new JsonArray();
                    int elementErrors = 0;
                    for (int r = 0; r < rows; r++)
                    {
                        var row = new JsonArray();
                        for (int c = 0; c < cols; c++)
                        {
                            try
                            {
                                object?[] elementArgs = { r, c, 0.0 };
                                int erc = Convert.ToInt32(ComInvoke(matrixObject, "GetMatrixElement", elementArgs));
                                double v = Convert.ToDouble(elementArgs[2]);
                                if (erc != 0)
                                {
                                    elementErrors++;
                                    row.Add(null);
                                }
                                else
                                {
                                    row.Add(Number(v));
                                }
                            }
                            catch (Exception ex)
                            {
                                elementErrors++;
                                row.Add(Number(double.NaN));
                                Log($"GetMatrixElement({r},{c}) failed: {ex.Message}");
                            }
                        }
                        values.Add(row);
                    }
                    info["values"] = values;
                    if (elementErrors > 0)
                    {
                        info["element_errors"] = elementErrors;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            info["matrix_error"] = ex.Message;
            Log("MatrixResultInfo failed: " + ex);
        }

        return info;
    }

    private static JsonObject SetValues(JsonObject args)
    {
        var ws = WorksheetAt(args);
        var itemsNode = args["items"] as JsonArray
                        ?? throw new ToolException("items must be an array");
        int timeout = IntArg(args, "timeout_seconds", -1);

        dynamic? setter = ws.CreateValuesSetter();
        if (setter == null)
        {
            throw new ToolException("CreateValuesSetter returned null");
        }

        var aliases = new List<string>();
        int itemIndex = 0;
        foreach (var itemNode in itemsNode)
        {
            if (itemNode is not JsonObject item)
            {
                throw new ToolException($"items[{itemIndex}] must be an object");
            }
            string alias = RequiredStr(item, "alias");
            string type = (StrArg(item, "type") ?? "real").ToLowerInvariant();
            switch (type)
            {
                case "real":
                case "scalar":
                {
                    double value = NodeDouble(item["value"], $"items[{itemIndex}].value");
                    string units = StrArg(item, "units") ?? "";
                    setter.AddScalarValue(alias, value, units);
                    break;
                }
                case "string":
                {
                    string value = StrArg(item, "value") ?? "";
                    setter.AddStringValue(alias, value);
                    break;
                }
                case "sexpr":
                case "s-expr":
                {
                    string value = StrArg(item, "value") ?? StrArg(item, "expr") ?? "";
                    setter.AddSExprValue(alias, value);
                    break;
                }
                case "matrix":
                {
                    if (item["value"] == null)
                    {
                        throw new ToolException($"items[{itemIndex}].value is required");
                    }
                    var data = ParseMatrix2D(item["value"], out int rows, out int cols);
                    var arr = new object[rows, cols];
                    for (int r = 0; r < rows; r++)
                    {
                        for (int c = 0; c < cols; c++)
                        {
                            arr[r, c] = data[r, c];
                        }
                    }
                    string units = StrArg(item, "units") ?? "";
                    setter.AddMatrixValue(alias, arr, units);
                    break;
                }
                default:
                    throw new ToolException(
                        $"items[{itemIndex}].type must be real, string, sexpr or matrix (got '{type}')");
            }
            aliases.Add(alias);
            itemIndex++;
        }

        dynamic? results = setter.SetValues(timeout);
        if (results == null)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "SetValues returned null",
                ["timeout_seconds"] = timeout,
                ["results"] = new JsonArray()
            };
        }

        int count = Convert.ToInt32(results.Count);
        var resultArray = new JsonArray();
        bool allOk = count == aliases.Count;
        for (int i = 0; i < count; i++)
        {
            int rc = Convert.ToInt32(results.GetResultByIndex(i));
            string alias = i < aliases.Count ? aliases[i] : "";
            if (rc != 0)
            {
                allOk = false;
            }
            resultArray.Add(new JsonObject
            {
                ["index"] = i,
                ["alias"] = alias,
                ["return_code"] = rc
            });
        }

        return new JsonObject
        {
            ["ok"] = allOk,
            ["count"] = count,
            ["timeout_seconds"] = timeout,
            ["results"] = resultArray
        };
    }

    private static JsonObject SubscribeEvents(JsonObject args)
    {
        dynamic app = App();
        bool enabled = BoolArg(args, "enabled", true);

        if (enabled)
        {
            if (_eventSink == null)
            {
                _eventSink = new MathcadEventSink();
            }
            _eventSink.Enabled = true;
            int rc = Convert.ToInt32(app.InitializeEvents2(_eventSink, true));
            _eventsSubscribed = rc == 0;
            return new JsonObject
            {
                ["ok"] = rc == 0,
                ["return_code"] = rc,
                ["subscribed"] = _eventsSubscribed,
                ["enabled"] = true,
                ["pending"] = EventBus.PendingCount
            };
        }

        _eventsSubscribed = false;
        if (_eventSink != null)
        {
            _eventSink.Enabled = false;
        }
        int failures = 0;
        foreach (int code in EventCodes)
        {
            try
            {
                int rc = Convert.ToInt32(app.UnsubscribeEvent(code));
                if (rc != 0)
                {
                    failures++;
                }
            }
            catch (Exception ex)
            {
                failures++;
                Log($"UnsubscribeEvent({code}) failed: {ex.Message}");
            }
        }
        return new JsonObject
        {
            ["ok"] = failures == 0,
            ["subscribed"] = false,
            ["enabled"] = false,
            ["failed_unsubscribes"] = failures
        };
    }

    private static JsonObject PollEvents(JsonObject args)
    {
        int max = IntArg(args, "max", 100);
        if (max < 0)
        {
            max = 0;
        }
        var events = EventBus.Poll(max);
        return new JsonObject
        {
            ["count"] = events.Count,
            ["subscribed"] = _eventsSubscribed,
            ["pending"] = EventBus.PendingCount,
            ["dropped"] = EventBus.Dropped,
            ["events"] = events
        };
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

    // Reflection late-binding bypasses the DLR's ITypeInfo scan, which fails
    // with TYPE_E_ELEMENTNOTFOUND on the Matrix proxy interface under Wine.
    private static object? ComInvoke(object target, string name, params object?[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);

    private static object? ComGet(object target, string name) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);

    // ---------------------------------------------------------------- args

    private static string? StrArg(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return null;
        }
        return node.GetValue<string>();
    }

    private static string RequiredStr(JsonObject args, string key) =>
        StrArg(args, key) ?? throw new ToolException(key + " is required");

    private static int IntArg(JsonObject args, string key, int def)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return def;
        }
        return ParseIntNode(node, key);
    }

    private static int IntArgRequired(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            throw new ToolException(key + " is required");
        }
        return ParseIntNode(node, key);
    }

    private static int ParseIntNode(JsonNode node, string key)
    {
        if (node is JsonValue v && v.TryGetValue<int>(out var i))
        {
            return i;
        }
        if (node is JsonValue v2 && v2.TryGetValue<long>(out var l) &&
            l >= int.MinValue && l <= int.MaxValue)
        {
            return (int)l;
        }
        if (node is JsonValue v3 && v3.TryGetValue<double>(out var d) &&
            d >= int.MinValue && d <= int.MaxValue)
        {
            return (int)Math.Round(d);
        }
        if (int.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        throw new ToolException(key + " must be an integer");
    }

    private static double DoubleArg(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            throw new ToolException(key + " is required");
        }
        return NodeDouble(node, key);
    }

    private static double NodeDouble(JsonNode? node, string what)
    {
        if (node == null)
        {
            throw new ToolException(what + " is required");
        }
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d))
            {
                return d;
            }
            if (v.TryGetValue<long>(out var l))
            {
                return l;
            }
            if (v.TryGetValue<int>(out var i))
            {
                return i;
            }
            if (v.TryGetValue<string>(out var s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var ds))
            {
                return ds;
            }
        }
        if (double.TryParse(node.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        throw new ToolException(what + " must be a number");
    }

    private static bool BoolArg(JsonObject args, string key, bool def)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return def;
        }
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b))
            {
                return b;
            }
            if (v.TryGetValue<string>(out var s))
            {
                if (bool.TryParse(s, out var bs))
                {
                    return bs;
                }
                if (s == "1") return true;
                if (s == "0") return false;
            }
            if (v.TryGetValue<int>(out var i))
            {
                return i != 0;
            }
        }
        var text = node.ToString();
        if (bool.TryParse(text, out var parsed))
        {
            return parsed;
        }
        throw new ToolException(key + " must be a boolean");
    }

    private static double[,] ParseMatrix2D(JsonNode? valuesNode, out int rows, out int cols)
    {
        if (valuesNode is not JsonArray outer || outer.Count == 0)
        {
            throw new ToolException("values must be a non-empty 2D array");
        }
        rows = outer.Count;
        cols = -1;
        var parsedRows = new List<double[]>();
        for (int r = 0; r < rows; r++)
        {
            if (outer[r] is not JsonArray row || row.Count == 0)
            {
                throw new ToolException($"values[{r}] must be a non-empty array");
            }
            if (cols < 0)
            {
                cols = row.Count;
            }
            else if (row.Count != cols)
            {
                throw new ToolException("all matrix rows must have the same length");
            }
            var arr = new double[cols];
            for (int c = 0; c < cols; c++)
            {
                arr[c] = NodeDouble(row[c], $"values[{r}][{c}]");
            }
            parsedRows.Add(arr);
        }
        var result = new double[rows, cols];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                result[r, c] = parsedRows[r][c];
            }
        }
        return result;
    }

    private static int ReadonlyOptionNumber(string name)
    {
        string key = name.Replace("_", "").Replace("-", "").Replace(" ", "");
        foreach (var kv in ReadonlyOptions)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        throw new ToolException(
            "unknown OpenEx option '" + name + "' (valid: " +
            string.Join(", ", ReadonlyOptions.Keys) + ")");
    }

    private static object ReadonlyOptionValue(string optionName, JsonNode? node)
    {
        bool isOperationsOption = string.Equals(
            optionName.Replace("_", "").Replace("-", "").Replace(" ", ""),
            "OperationsWithEnabledStateGeneration", StringComparison.OrdinalIgnoreCase);

        if (node == null)
        {
            return isOperationsOption ? 0 : "";
        }
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b))
            {
                // OperationsWithEnabledStateGeneration carries WorksheetOperations
                // flags (None=0, Save=1), not a VARIANT_BOOL.
                return isOperationsOption ? (b ? 1 : 0) : b;
            }
            if (isOperationsOption && v.TryGetValue<string>(out var sv))
            {
                if (string.Equals(sv, "Save", StringComparison.OrdinalIgnoreCase)) return 1;
                if (string.Equals(sv, "None", StringComparison.OrdinalIgnoreCase)) return 0;
            }
            if (v.TryGetValue<int>(out var i))
            {
                return i;
            }
            if (v.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue)
            {
                return (int)l;
            }
            if (v.TryGetValue<double>(out var d) && Math.Abs(d - Math.Round(d)) < 1e-9)
            {
                return (int)Math.Round(d);
            }
            if (v.TryGetValue<string>(out var s))
            {
                if (bool.TryParse(s, out var bs))
                {
                    return bs;
                }
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si))
                {
                    return si;
                }
                return s;
            }
        }
        return node.ToJsonString();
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
            : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture))!;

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

    private const string WorksheetIndexSchema =
        """{"type":"integer","description":"0-based worksheet index (default 1 if omitted; see mathcad_list_worksheets)"}""";

    private const string WorksheetNameSchema =
        """{"type":"string","description":"worksheet name or full path (case-insensitive alternative to index)"}""";

    private static string WsSchema(string extraProps = "", string required = "")
    {
        var props = "{\"index\":" + WorksheetIndexSchema + ",\"worksheet\":" + WorksheetNameSchema +
                    (extraProps.Length > 0 ? "," + extraProps : "") + "}";
        var schema = "{\"type\":\"object\",\"properties\":" + props;
        if (required.Length > 0)
        {
            var names = required.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            schema += ",\"required\":[" + string.Join(",", names.Select(n => "\"" + n + "\"")) + "]";
        }
        return schema + "}";
    }

    private static readonly (string name, string description, string schema)[] ToolDefs =
    {
        ("mathcad_status",
         "Report whether Mathcad Prime is running and, if so, its version, open worksheet count, visibility and active worksheet.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_launch",
         "Start Mathcad Prime (GUI) if it is not running, wait for the main window, then attach over COM.",
         """{"type":"object","properties":{"timeout_seconds":{"type":"integer","description":"seconds to wait for the main window (default 120)"}}}"""),
        ("mathcad_open",
         "Open a worksheet (.mcdx/.mctx) or create a new one when path is empty. Linux paths are mapped to Z:\\ automatically.",
         """{"type":"object","properties":{"path":{"type":"string","description":"worksheet path; omit or empty for a new untitled worksheet"}}}"""),
        ("mathcad_open_ex",
         "Open a worksheet via OpenEx with WorksheetReadonlyOptions (FileLocationHistoryDisabled, OperationsWithEnabledStateGeneration, RequestToUpdateInputsEnabled, CaseInsensitiveAliasComparisonEnabled).",
         """{"type":"object","properties":{"path":{"type":"string","description":"worksheet path; omit or empty for new"},"options":{"type":"object","description":"map of option name to bool/int value"}}}"""),
        ("mathcad_list_worksheets",
         "List open worksheets with index, name, title, full path, modified/read-only state, working directory, tab name, closing prompt, displayed path and calculation timeout where readable.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_visible",
         "Get or set Application.Visible (omit visible to read current state).",
         """{"type":"object","properties":{"visible":{"type":"boolean","description":"true to show the Mathcad window, false to hide it"}}}"""),
        ("mathcad_active_worksheet",
         "Return info about Application.ActiveWorksheet, or a null active when none is active.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_close_all",
         "Close every open worksheet with the given save option (CloseAll).",
         """{"type":"object","properties":{"save":{"type":"string","enum":["save","prompt","discard"]}}}"""),
        ("mathcad_activate",
         "Bring a worksheet to the front. Address by index or worksheet name/path.",
         WsSchema()),
        ("mathcad_close",
         "Close a worksheet. save = save | prompt | discard (default discard).",
         WsSchema("\"save\":{\"type\":\"string\",\"enum\":[\"save\",\"prompt\",\"discard\"]}")),
        ("mathcad_save",
         "Save a worksheet in place.",
         WsSchema()),
        ("mathcad_save_as",
         "Save a worksheet under a new path (.mcdx or .mctx).",
         WsSchema("\"path\":{\"type\":\"string\"}", "path")),
        ("mathcad_recalculate",
         "Recalculate the whole worksheet (Worksheet.Synchronize).",
         WsSchema()),
        ("mathcad_pause",
         "Pause calculation of a worksheet.",
         WsSchema()),
        ("mathcad_resume",
         "Resume calculation of a worksheet.",
         WsSchema()),
        ("mathcad_set_title",
         "Set the worksheet title.",
         WsSchema("\"title\":{\"type\":\"string\"}", "title")),
        ("mathcad_set_calculation_timeout",
         "Set Worksheet.DefaultCalculationTimeout (seconds) for default Get/SetValue operations.",
         WsSchema("\"seconds\":{\"type\":\"integer\"}", "seconds")),
        ("mathcad_inputs",
         "List the input-control aliases defined in a worksheet.",
         WsSchema()),
        ("mathcad_outputs",
         "List the output-control aliases defined in a worksheet.",
         WsSchema()),
        ("mathcad_set_value",
         "Set a numeric value (and optional units) on an input control by alias. Needs an Input Control region in the worksheet.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"value\":{\"type\":\"number\"},\"units\":{\"type\":\"string\"}", "alias,value")),
        ("mathcad_get_value",
         "Read an output control by alias (OutputGetValue: real / string / matrix, units, error code).",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_value_as",
         "Read an output control by alias converted to the requested units (OutputGetRealValueAs).",
         WsSchema("\"alias\":{\"type\":\"string\"},\"units\":{\"type\":\"string\"}", "alias,units")),
        ("mathcad_get_input_value",
         "Read an input control by alias (InputGetValue).",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_string",
         "Set a string value on an input control by alias.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"value\":{\"type\":\"string\"}", "alias,value")),
        ("mathcad_get_string",
         "Read an output control string by alias.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_sexpr",
         "Set an S-expression value on an input control by alias.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"expr\":{\"type\":\"string\"}", "alias,expr")),
        ("mathcad_get_sexpr",
         "Read an output control S-expression by alias.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_matrix",
         "Set a numeric matrix (2D array of values) and optional units on an input control by alias. Needs an Input Control region.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"values\":{\"type\":\"array\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"}}},\"units\":{\"type\":\"string\"}", "alias,values")),
        ("mathcad_get_matrix",
         "Read an output control matrix by alias (OutputGetMatrixValue), returned as rows/columns/values JSON array of arrays.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_input_matrix",
         "Read an input control matrix by alias (InputGetMatrixValue), returned as rows/columns/values JSON array of arrays.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_matrix_as",
         "Read an output control matrix by alias converted to requested units (OutputGetMatrixValueAs).",
         WsSchema("\"alias\":{\"type\":\"string\"},\"units\":{\"type\":\"string\"}", "alias,units")),
        ("mathcad_set_values",
         "Batch-set several input controls by alias using ValuesSetter methods (real, string, sexpr or matrix) and SetValues(timeout_seconds); returns per-item return codes.",
         WsSchema("\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"alias\":{\"type\":\"string\"},\"type\":{\"type\":\"string\",\"enum\":[\"real\",\"string\",\"sexpr\",\"matrix\"]},\"value\":{},\"units\":{\"type\":\"string\"}},\"required\":[\"alias\",\"type\",\"value\"]}},\"timeout_seconds\":{\"type\":\"integer\",\"description\":\"seconds passed to SetValues; -1 waits indefinitely (default -1)\"}", "items")),
        ("mathcad_subscribe_events",
         "Register or unregister the IMathcadPrimeEvents2 COM event sink (Application.InitializeEvents2). Events are queued for mathcad_events_poll.",
         """{"type":"object","properties":{"enabled":{"type":"boolean","description":"true to subscribe (default), false to unsubscribe"}}}"""),
        ("mathcad_events_poll",
         "Drain queued Mathcad events (OnWorksheetModified/Saved/Closed/Renamed/StatesGenerated/StatesGenerating/InputsOutputsSelected/RequestToUpdateInputs/OnExit).",
         """{"type":"object","properties":{"max":{"type":"integer","description":"maximum events to return (default 100)"}}}"""),
        ("mathcad_mcdx_info",
         "Read a .mcdx/.mctx package directly with no Mathcad process: zip entries, docProps title/creator, calculation settings, region counts and worksheet dimensions.",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
        ("mathcad_mcdx_regions",
         "Read mathcad/worksheet.xml from a .mcdx/.mctx and return one entry per region (id, type, label/alias, expression or text content, result refs, geometry).",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
        ("mathcad_mcdx_results",
         "Read mathcad/result.xml from a .mcdx/.mctx and return cached result values, errors/warnings and trace summaries per result/region reference (also embedded symbolic results).",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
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
