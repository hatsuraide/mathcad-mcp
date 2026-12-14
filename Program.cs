// MathcadMcp — MCP (stdio, JSON-RPC 2.0) server that drives Mathcad Prime through
// its COM automation server (ProgID MathcadPrime.Application), plus a direct
// .mcdx/.mctx package reader that needs no running Mathcad.
//
// Runs as a Windows .NET 8 console app inside a Wine prefix (started by a small
// launcher script), so COM activation, path mapping and the Mathcad process
// live in the same Wine session. Compiles on Linux with
// EnableWindowsTargeting; the install directory can be overridden with
// MATHCAD_INSTALL_DIR.
//
// Protocol: newline-delimited JSON on stdin/stdout, one message per line.
// Everything diagnostic goes to stderr so stdout stays a clean MCP stream.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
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

    private const int DefaultToolTimeoutSeconds = 180;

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
    private static readonly object SendGate = new();

    private static readonly BlockingCollection<PendingTool> ToolQueue = new();
    private static readonly object ToolGate = new();
    private static PendingTool? _inFlight;
    private static long _inFlightStart;
    private static int _inFlightTimeout;
    private static volatile bool _readerDone;

    private const uint WM_CLOSE = 0x0010;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    // ---------------------------------------------------------------- plumbing

    private static void Log(string msg) => Console.Error.WriteLine("[mathcad-mcp] " + msg);

    private static void Send(JsonNode message)
    {
        lock (SendGate)
        {
            _out.WriteLine(message.ToJsonString());
            _out.Flush();
        }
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

    private static void SendToolText(JsonNode? id, string text, bool isError) =>
        SendResult(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }),
            ["isError"] = isError
        });

    private static readonly string[] SupportedProtocolVersions =
    {
        "2024-11-05", "2025-03-26", "2025-06-18"
    };

    private sealed class PendingTool
    {
        public JsonNode? Id;
        public string Name = "";
        public JsonObject Args = new();
        public int TimeoutSeconds = DefaultToolTimeoutSeconds;
        public bool Responded;
    }

    private static int Main()
    {
        // Console.InputEncoding/OutputEncoding throw under Wine when stdio is a
        // pipe; take the raw streams and wrap them in UTF-8 ourselves.
        var utf8 = new UTF8Encoding(false);
        _in = new StreamReader(Console.OpenStandardInput(), utf8);
        _out = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };

        var readerThread = new Thread(ReaderLoop) { IsBackground = true, Name = "mcp-reader" };
        var workerThread = new Thread(ToolWorkerLoop) { IsBackground = true, Name = "mcp-tools" };
        try
        {
            workerThread.SetApartmentState(ApartmentState.STA);
        }
        catch
        {
            // Non-Windows build host: best effort only.
        }
        workerThread.Start();
        readerThread.Start();

        while (!_readerDone)
        {
            Thread.Sleep(100);
            CheckToolTimeout();
        }

        // Let an in-flight tool call finish so its reply reaches the pipe.
        var drainDeadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < drainDeadline)
        {
            bool busy;
            lock (ToolGate)
            {
                busy = _inFlight != null && !_inFlight.Responded;
            }
            if (!busy && ToolQueue.Count == 0)
            {
                break;
            }
            CheckToolTimeout();
            Thread.Sleep(50);
        }
        ToolQueue.CompleteAdding();
        workerThread.Join(2000);
        return 0;
    }

    private static void ReaderLoop()
    {
        try
        {
            string? line;
            while ((line = _in.ReadLine()) != null)
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }
                HandleLine(line);
            }
        }
        catch (Exception ex)
        {
            Log("stdin reader failed: " + ex.Message);
        }
        finally
        {
            _readerDone = true;
        }
    }

    private static void HandleLine(string line)
    {
        JsonNode? request;
        try
        {
            request = JsonNode.Parse(line);
        }
        catch (Exception ex)
        {
            Log("unparseable line: " + ex.Message);
            SendError(null, -32700, "parse error: " + ex.Message);
            return;
        }

        if (request is not JsonObject obj)
        {
            SendError(null, -32600, "invalid request: expected a JSON object");
            return;
        }

        bool hasId = obj.TryGetPropertyValue("id", out var idNode);
        JsonNode? id = hasId ? idNode : null;
        if (!obj.TryGetPropertyValue("method", out var methodNode) ||
            methodNode is not JsonValue methodValue ||
            !methodValue.TryGetValue<string>(out var method) ||
            string.IsNullOrEmpty(method))
        {
            SendError(id, -32600, "invalid request: method must be a string");
            return;
        }

        if (!hasId)
        {
            // Notification (notifications/initialized, notifications/cancelled, ...): no reply.
            return;
        }

        try
        {
            switch (method)
            {
                case "initialize":
                    HandleInitialize(id, obj["params"]);
                    break;
                case "ping":
                    SendResult(id, new JsonObject());
                    break;
                case "tools/list":
                    SendResult(id, new JsonObject { ["tools"] = ToolCatalog() });
                    break;
                case "tools/call":
                    EnqueueToolCall(id, obj["params"]);
                    break;
                default:
                    SendError(id, -32601, "method not found: " + method);
                    break;
            }
        }
        catch (ArgException aex)
        {
            SendError(id, -32602, aex.Message);
        }
        catch (Exception ex)
        {
            Log("handler failed: " + ex);
            SendError(id, -32603, "internal error: " + DescribeException(ex));
        }
    }

    private static void EnqueueToolCall(JsonNode? id, JsonNode? param)
    {
        if (param is not JsonObject callParams)
        {
            throw new ArgException("tools/call params must be an object");
        }
        if (!callParams.TryGetPropertyValue("name", out var nameNode) ||
            nameNode is not JsonValue nameValue ||
            !nameValue.TryGetValue<string>(out var name) ||
            name.Length == 0)
        {
            throw new ArgException("tool name must be a non-empty string");
        }

        JsonObject args;
        if (!callParams.TryGetPropertyValue("arguments", out var argsNode) || argsNode == null)
        {
            args = new JsonObject();
        }
        else if (argsNode is JsonObject argsObject)
        {
            args = argsObject;
        }
        else
        {
            throw new ArgException("arguments must be an object");
        }

        if (!IsKnownTool(name))
        {
            throw new ArgException("unknown tool: " + name);
        }

        int timeoutSeconds = DefaultToolTimeoutSeconds;
        if (name == "mathcad_launch" &&
            args.TryGetPropertyValue("timeout_seconds", out var tsNode) &&
            tsNode is JsonValue tsValue && tsValue.TryGetValue<int>(out var ts) && ts > 0)
        {
            timeoutSeconds = Math.Max(timeoutSeconds, ts + 60);
        }

        ToolQueue.Add(new PendingTool
        {
            Id = id?.DeepClone(),
            Name = name,
            Args = args,
            TimeoutSeconds = timeoutSeconds
        });
    }

    private static void ToolWorkerLoop()
    {
        try
        {
            foreach (var req in ToolQueue.GetConsumingEnumerable())
            {
                lock (ToolGate)
                {
                    _inFlight = req;
                    _inFlightStart = Stopwatch.GetTimestamp();
                    _inFlightTimeout = req.TimeoutSeconds;
                }

                string text = "";
                bool isError = false;
                int? rpcCode = null;
                string? rpcMessage = null;
                try
                {
                    text = CallTool(req.Name, req.Args);
                }
                catch (ArgException aex)
                {
                    rpcCode = -32602;
                    rpcMessage = aex.Message;
                }
                catch (Exception ex)
                {
                    text = ex is ToolException ? ex.Message : DescribeException(ex);
                    isError = true;
                }

                bool alreadyResponded;
                lock (ToolGate)
                {
                    alreadyResponded = req.Responded;
                    if (!alreadyResponded)
                    {
                        req.Responded = true;
                    }
                    _inFlight = null;
                }
                if (alreadyResponded)
                {
                    continue;
                }

                if (rpcCode.HasValue)
                {
                    SendError(req.Id, rpcCode.Value, rpcMessage!);
                    continue;
                }
                if (!isError && PayloadIsError(text))
                {
                    isError = true;
                }
                SendToolText(req.Id, text, isError);
            }
        }
        catch (Exception ex)
        {
            Log("tool worker stopped: " + ex);
        }
    }

    private static void CheckToolTimeout()
    {
        PendingTool? timedOut = null;
        int timeout = 0;
        lock (ToolGate)
        {
            if (_inFlight == null || _inFlight.Responded)
            {
                return;
            }
            double elapsed = (Stopwatch.GetTimestamp() - _inFlightStart) / (double)Stopwatch.Frequency;
            if (elapsed <= _inFlightTimeout)
            {
                return;
            }
            _inFlight.Responded = true;
            timedOut = _inFlight;
            timeout = _inFlightTimeout;
        }
        Log($"tool call timed out after {timeout}s: {timedOut.Name}");
        SendToolText(timedOut.Id, "tool call timed out after " + timeout + "s: " + timedOut.Name, true);
    }

    private static bool PayloadIsError(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject obj)
            {
                return false;
            }
            if (obj.TryGetPropertyValue("ok", out var okNode) &&
                okNode is JsonValue okValue && okValue.TryGetValue<bool>(out var ok) && !ok)
            {
                return true;
            }
            foreach (var key in new[] { "error", "matrix_error", "com_error" })
            {
                if (obj.TryGetPropertyValue(key, out var errNode) && errNode != null)
                {
                    return true;
                }
            }
            foreach (var key in new[] { "error_code", "element_errors" })
            {
                if (obj.TryGetPropertyValue(key, out var codeNode) &&
                    codeNode is JsonValue codeValue &&
                    codeValue.TryGetValue<int>(out var code) && code != 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Non-JSON payloads are plain text, not error markers.
        }
        return false;
    }

    private static void HandleInitialize(JsonNode? id, JsonNode? param)
    {
        string? requested = null;
        if (param is JsonObject p &&
            p.TryGetPropertyValue("protocolVersion", out var pvNode) &&
            pvNode is JsonValue pvValue)
        {
            pvValue.TryGetValue<string>(out requested);
        }
        string version = requested != null && SupportedProtocolVersions.Contains(requested)
            ? requested
            : "2024-11-05";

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
                ["version"] = "0.3.0"
            }
        });
    }

    // ---------------------------------------------------------------- COM glue

    private static dynamic App()
    {
        if (!ProcsRunning())
        {
            ReleaseApp();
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
                Log("cached COM application is stale (" + DescribeException(ex) + "); reattaching");
                ReleaseApp();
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
                ReleaseApp();
                if (!ProcsRunning())
                {
                    break;
                }
                Thread.Sleep(300);
            }
        }

        throw new ToolException("failed to attach to MathcadPrime.Application: " + DescribeException(last));
    }

    private static void ReleaseApp()
    {
        // Dropping the RCW and letting the finalizer release it is what actually
        // drops the last automation connection; FinalReleaseComObject here makes
        // Wine fault once the server has shut its side down.
        _app = null;
        ResetEvents();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private static void ResetEvents()
    {
        _eventsSubscribed = false;
        if (_eventSink != null)
        {
            _eventSink.Enabled = false;
        }
        EventBus.Reset();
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
            bool hasDirectory = byName.IndexOf('/') >= 0 || byName.IndexOf('\\') >= 0 ||
                                (byName.Length >= 2 && byName[1] == ':');
            var names = new List<string>();
            var matches = new List<(int index, string label, object ws)>();
            for (int i = 0; i < count; i++)
            {
                dynamic ws = sheets.Item(i);
                string name = "", full = "";
                try { name = ws.Name ?? ""; } catch { }
                try { full = ws.FullName ?? ""; } catch { }
                names.Add(name.Length > 0 ? name : full);
                string fullBase = BaseName(full);
                string fullStem = StripExtension(fullBase);
                bool match;
                if (hasDirectory)
                {
                    match = string.Equals(full, byName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(full, win, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    match = string.Equals(name, byName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, rawStem, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fullBase, rawBase, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fullStem, rawStem, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(full, byName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fullBase, byName, StringComparison.OrdinalIgnoreCase);
                }
                if (match)
                {
                    matches.Add((i, i + ":" + (full.Length > 0 ? full : name), (object)ws));
                }
            }
            if (matches.Count == 1)
            {
                return ((dynamic)matches[0].ws, matches[0].index);
            }
            if (matches.Count > 1)
            {
                throw new ToolException(
                    "worksheet '" + byName + "' is ambiguous: matches " +
                    string.Join(", ", matches.Select(m => m.label)) +
                    "; pass index or a full path");
            }
            throw new ToolException(
                "no open worksheet matches '" + byName + "' (open: " + string.Join(", ", names) + ")");
        }

        if (args.TryGetPropertyValue("index", out var indexNode) && indexNode != null)
        {
            int index = ParseIntNode(indexNode, "index");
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

        // Default: the active worksheet (Application.ActiveWorksheet).
        dynamic? active = null;
        try { active = app.ActiveWorksheet; } catch { }
        if (active == null)
        {
            throw new ToolException("no active worksheet; open or create one, or pass index or worksheet");
        }
        int activeIndex = IndexOfWorksheet(app, active, -1);
        if (activeIndex < 0)
        {
            throw new ToolException("active worksheet is not in the Worksheets collection; pass index or worksheet");
        }
        return (active, activeIndex);
    }

    private static dynamic WorksheetAt(JsonObject args) => ResolveWorksheet(args).ws;

    private static string BaseName(string path) =>
        path.Replace('\\', '/').TrimEnd('/').Split('/').LastOrDefault() ?? path;

    private static string StripExtension(string name)
    {
        foreach (string ext in new[] { ".mcdx", ".mctx" })
        {
            if (name.Length > ext.Length && name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return name.Substring(0, name.Length - ext.Length);
            }
        }
        return name;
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
        path = path.Trim();
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal))
        {
            string? home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home))
            {
                path = home.TrimEnd('/') + (path.Length > 1 ? path.Substring(1) : "");
            }
        }
        if (path.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return path.Replace('/', '\\');
        }
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        {
            return NormalizeWinPath(path.Replace('/', '\\'));
        }
        if (path.StartsWith("/", StringComparison.Ordinal) ||
            path.StartsWith("\\", StringComparison.Ordinal))
        {
            return NormalizeWinPath(("Z:" + path).Replace('/', '\\'));
        }
        string cwd = Directory.GetCurrentDirectory();
        string cwdWin = cwd.StartsWith("/", StringComparison.Ordinal)
            ? "Z:" + cwd.Replace('/', '\\')
            : cwd.Replace('/', '\\');
        return NormalizeWinPath((cwdWin.TrimEnd('\\') + "\\" + path).Replace('/', '\\'));
    }

    private static string NormalizeWinPath(string path)
    {
        string root = "";
        int start = 0;
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        {
            root = path.Substring(0, 2);
            start = 2;
        }
        var parts = path.Substring(start).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (string part in parts)
        {
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }
            stack.Add(part);
        }
        return root + "\\" + string.Join("\\", stack);
    }

    private static dynamic? TryGetActiveWorksheet(dynamic app)
    {
        try { return app.ActiveWorksheet; } catch { return null; }
    }

    private static JsonObject WorksheetInfo(dynamic ws, int index, bool active = false)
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
            ["readOnly"] = readOnly,
            ["active"] = active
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
                // Mathcad keeps one pristine blank "Untitled" worksheet alive
                // (closing it just makes Mathcad create another one). Close any
                // remaining real worksheets, then treat only a pristine blank
                // as zero remaining user worksheets.
                int guard = 0;
                int after = (int)app.Worksheets.Count;
                while (after > 0 && !RemainingArePristineBlank(app) && guard++ < 16)
                {
                    int previous = after;
                    try
                    {
                        dynamic remainingSheet = app.Worksheets.Item(after - 1);
                        if (remainingSheet == null)
                        {
                            break;
                        }
                        remainingSheet.Close(saveOption);
                    }
                    catch (Exception ex)
                    {
                        Log("close_all extra close failed: " + DescribeException(ex));
                        break;
                    }
                    after = (int)app.Worksheets.Count;
                    if (after >= previous && !RemainingArePristineBlank(app))
                    {
                        break;
                    }
                }
                bool pristineOnly = RemainingArePristineBlank(app);
                int remaining = pristineOnly ? 0 : after;
                return Json(new JsonObject
                {
                    ["ok"] = remaining == 0,
                    ["closed"] = Math.Max(0, before - after),
                    ["remaining"] = remaining,
                    ["pristine_blank"] = after > 0 && pristineOnly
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
                try
                {
                    double real = Convert.ToDouble(result.RealResult);
                    var num = Number(real);
                    info["real"] = num;
                    if (num == null)
                    {
                        info["non_finite"] = true;
                    }
                }
                catch { }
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
                string? value = ws.OutputGetStringValue(alias);
                if (value == null)
                {
                    return Json(new JsonObject { ["value"] = null, ["error"] = "no string value (null)" });
                }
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
                // The COM worksheet exposes no OutputGetSExprValue; an S-expression
                // output comes back through OutputGetValue as a string result.
                var ws = WorksheetAt(args);
                string alias = RequiredStr(args, "alias");
                dynamic? result = ws.OutputGetValue(alias);
                if (result == null)
                {
                    return Json(new JsonObject { ["value"] = null, ["error"] = "no result (null)" });
                }
                var info = new JsonObject { ["value"] = null };
                try
                {
                    int ec = Convert.ToInt32(result.ErrorCode);
                    if (ec != 0)
                    {
                        info["error_code"] = ec;
                    }
                }
                catch { }
                try
                {
                    string? s = result.StringResult;
                    if (s != null)
                    {
                        info["value"] = s;
                    }
                    else
                    {
                        info["error"] = "no string value (null)";
                    }
                }
                catch (Exception ex)
                {
                    info["error"] = DescribeException(ex);
                }
                return Json(info);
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
                return Json(Quit(args));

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
                        Log("kill failed for pid " + p.Id + ": " + DescribeException(ex));
                    }
                }
                ReleaseApp();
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

            case "mathcad_workspace_create":
                return Json(WorkspaceCreate(args));

            case "mathcad_help":
                return Json(new JsonObject { ["help"] = HelpText });

            default:
                throw new ArgException("unknown tool: " + name);
        }
    }

    private static bool RemainingArePristineBlank(dynamic app)
    {
        try
        {
            dynamic sheets = app.Worksheets;
            int count = (int)sheets.Count;
            if (count == 0)
            {
                return true;
            }
            for (int i = 0; i < count; i++)
            {
                dynamic ws = sheets.Item(i);
                if (ws == null)
                {
                    return false;
                }
                string full = "", name = "";
                try { full = ws.FullName ?? ""; } catch { }
                try { name = ws.Name ?? ""; } catch { }
                if (full.Length > 0 || !name.StartsWith("Untitled", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                bool modified = true;
                try { modified = (bool)ws.Modified; } catch { modified = true; }
                if (modified)
                {
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static JsonObject Quit(JsonObject args)
    {
        if (!ProcsRunning())
        {
            ReleaseApp();
            return new JsonObject { ["ok"] = true, ["was_running"] = false };
        }

        // Application.Quit alone never closes the app while this process
        // holds the automation connection, and the proxy disconnect that
        // follows faults Wine's COM marshaller. Close each worksheet with
        // the requested save option, ask the main window to close with
        // WM_CLOSE (a clean exit lets the next launch register COM again),
        // and only force-kill the process tree if that does not finish.
        int saveOption = SaveOptionValue(StrArg(args, "save") ?? "discard");
        int closed = 0, failed = 0, remaining = -1;
        dynamic? app = null;
        try
        {
            app = App();
            int initial = (int)app.Worksheets.Count;
            for (int i = initial - 1; i >= 0; i--)
            {
                try
                {
                    dynamic ws = app.Worksheets.Item(i);
                    if (ws == null)
                    {
                        failed++;
                        continue;
                    }
                    ws.Close(saveOption);
                    closed++;
                }
                catch (Exception ex)
                {
                    Log($"close of worksheet {i} failed: {DescribeException(ex)}");
                    failed++;
                }
            }
            try { remaining = (int)app.Worksheets.Count; } catch { remaining = -1; }
        }
        catch (Exception ex)
        {
            Log("mathcad_quit could not close worksheets over COM: " + DescribeException(ex));
            failed++;
        }

        bool pristineOnly = false;
        object? appObject = app;
        if (failed == 0 && remaining > 0 && appObject != null)
        {
            try { pristineOnly = RemainingArePristineBlank((dynamic)appObject); } catch { }
        }
        bool safeToQuit = failed == 0 && (remaining == 0 || pristineOnly);
        if (pristineOnly)
        {
            remaining = 0;
        }
        if (safeToQuit && appObject != null)
        {
            // A hidden Mathcad window has no usable MainWindowHandle; make it
            // visible over COM so WM_CLOSE reaches the real main window.
            try { ((dynamic)appObject).Visible = true; } catch { }
        }
        ReleaseApp();

        if (!safeToQuit)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["was_running"] = true,
                ["closed"] = closed,
                ["close_failures"] = failed,
                ["remaining"] = remaining,
                ["graceful"] = false,
                ["forced_kill"] = false,
                ["error"] = "quit skipped: worksheets did not all close cleanly (failed=" + failed +
                            ", remaining=" + remaining + "); resolve prompts or unsaved worksheets first"
            };
        }

        bool posted = false;
        foreach (IntPtr hwnd in FindMathcadWindows())
        {
            try
            {
                if (PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                {
                    posted = true;
                }
            }
            catch (Exception ex)
            {
                Log("WM_CLOSE failed: " + DescribeException(ex));
            }
        }
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && ProcsRunning())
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
                catch (Exception ex) { Log("kill failed for pid " + p.Id + ": " + DescribeException(ex)); }
            }
            for (int i = 0; i < 10 && ProcsRunning(); i++)
            {
                Thread.Sleep(300);
            }
        }
        bool alive = ProcsRunning();
        ReleaseApp();

        return new JsonObject
        {
            ["ok"] = !alive,
            ["was_running"] = true,
            ["closed"] = closed,
            ["close_failures"] = failed,
            ["remaining"] = remaining,
            ["graceful"] = posted && !forcedKill,
            ["forced_kill"] = forcedKill
        };
    }

    private static List<IntPtr> FindMathcadWindows()
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName("MathcadPrime"))
        {
            try { pids.Add((uint)p.Id); } catch { }
        }
        var found = new List<IntPtr>();
        var fallback = new List<IntPtr>();
        if (pids.Count > 0)
        {
            EnumWindows((hwnd, _) =>
            {
                try
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid == 0 || !pids.Contains(pid))
                    {
                        return true;
                    }
                    int len = GetWindowTextLengthW(hwnd);
                    string title = "";
                    if (len > 0)
                    {
                        var sb = new StringBuilder(len + 1);
                        GetWindowTextW(hwnd, sb, sb.Capacity);
                        title = sb.ToString();
                    }
                    if (title.IndexOf("Mathcad", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        found.Add(hwnd);
                    }
                    else if (IsWindowVisible(hwnd) && len > 0)
                    {
                        fallback.Add(hwnd);
                    }
                }
                catch
                {
                    // ignore window enumeration hiccups
                }
                return true;
            }, IntPtr.Zero);
        }
        if (found.Count > 0)
        {
            return found;
        }
        if (fallback.Count > 0)
        {
            return fallback;
        }
        // Last resort: the process's own main window handle.
        foreach (var p in Process.GetProcessesByName("MathcadPrime"))
        {
            try
            {
                p.Refresh();
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    found.Add(p.MainWindowHandle);
                }
            }
            catch { }
        }
        return found;
    }

    private static JsonObject WorkspaceCreate(JsonObject args)
    {
        dynamic app = App();
        string? path = StrArg(args, "path");
        string target = string.IsNullOrEmpty(path) ? "" : ToWinPath(path);
        dynamic? ws = app.Open("");
        if (ws == null)
        {
            throw new ToolException("Open returned null for a new worksheet");
        }
        int count = (int)app.Worksheets.Count;
        int index = IndexOfWorksheet(app, ws, count - 1);

        string? title = StrArg(args, "title");
        if (title == null)
        {
            title = string.IsNullOrEmpty(path) ? "Untitled" : StripExtension(BaseName(path));
            if (title.Length == 0)
            {
                title = "Untitled";
            }
        }
        ws.SetTitle(title);
        if (target.Length > 0)
        {
            ws.SaveAs(target);
        }

        int activeIndex = -1;
        dynamic? active = TryGetActiveWorksheet(app);
        if (active != null)
        {
            activeIndex = IndexOfWorksheet(app, active, -1);
        }
        return WorksheetInfo(ws, index, activeIndex == index);
    }

    private const string HelpText =
        "create: mathcad_workspace_create {path?, title?} makes a new worksheet, saves it and sets its title; mathcad_open {path} opens an existing file.\n" +
        "save/close: mathcad_save, mathcad_save_as {path}, mathcad_close {index?, worksheet?, save?}; close defaults to save:\"discard\".\n" +
        "close_all and quit also default to save:\"discard\"; quit never force-kills if a close failed.\n" +
        "index is 0-based (mathcad_list_worksheets); omit index/worksheet to act on the active worksheet.\n" +
        "mathcad_status and mathcad_list_worksheets include active per worksheet.\n" +
        "recalculate after edits with mathcad_recalculate; pause/resume use mathcad_pause / mathcad_resume.\n" +
        "values: mathcad_set_value, mathcad_set_string, mathcad_set_sexpr, mathcad_set_matrix, mathcad_set_values.\n" +
        "reads: mathcad_get_value, mathcad_get_value_as, mathcad_get_string, mathcad_get_sexpr, mathcad_get_matrix.\n" +
        "alias value tools need Input Control / Output Control regions; list aliases with mathcad_inputs / mathcad_outputs.\n" +
        "Linux paths like /tmp/x.mcdx map to Z:\\tmp\\x.mcdx automatically.\n" +
        "Typical flow: workspace_create -> set values -> recalculate -> get outputs -> save -> close.\n" +
        "mathcad_mcdx_* reads .mcdx/.mctx files directly without Mathcad running.\n" +
        "Errors return isError:true with a JSON payload carrying ok:false, error or a nonzero error_code.";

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
                    snapshot["activeWorksheet"] = WorksheetInfo(active, idx, true);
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
                ["com_error"] = DescribeException(ex)
            };
        }
    }

    private static JsonObject Launch(int timeoutSeconds)
    {
        bool alreadyRunning = ProcsRunning();
        bool started = false;

        if (!alreadyRunning)
        {
            if (!File.Exists(ExePath))
            {
                throw new ToolException("MathcadPrime.exe not found at " + ExePath);
            }

            // Run the apphost, not `dotnet.exe MathcadPrime.dll`: native pieces
            // (symbolic engine) resolve paths relative to the process EXE.
            // No pipe redirection: a child inheriting the server's stdout would
            // corrupt the JSON-RPC stream.
            var psi = new ProcessStartInfo(ExePath)
            {
                WorkingDirectory = InstallDir,
                UseShellExecute = true
            };
            Process.Start(psi);
            started = true;
            Log("started MathcadPrime.exe");
        }

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, timeoutSeconds));
        bool windowed = alreadyRunning;
        if (!alreadyRunning)
        {
            while (true)
            {
                if (!ProcsRunning())
                {
                    ReleaseApp();
                    throw new ToolException("MathcadPrime.exe exited before its window appeared");
                }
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
                if (DateTime.UtcNow >= deadline)
                {
                    throw new ToolException("timed out waiting for the Mathcad window after " + timeoutSeconds + "s");
                }
                Thread.Sleep(250);
            }
        }

        // If Mathcad was already running it may be hidden (Visible=false) and
        // its window title empty; skip the window wait and go straight to COM.
        // Poll until the object answers within the same overall deadline.
        string? lastError = null;
        int attempt = 0;
        while (true)
        {
            attempt++;
            if (!ProcsRunning())
            {
                ReleaseApp();
                throw new ToolException("MathcadPrime.exe exited before COM answered" +
                                        (lastError != null ? ": " + lastError : ""));
            }
            try
            {
                dynamic app = App();
                string version = app.GetVersion() ?? "";
                int count = 0;
                try { count = (int)app.Worksheets.Count; } catch { }
                if (attempt > 1)
                {
                    Log($"COM answered after {attempt} attempt(s)");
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
                lastError = DescribeException(ex);
                if (attempt == 1 || attempt % 10 == 0)
                {
                    Log($"COM attach attempt {attempt} failed: {lastError}");
                }
                ReleaseApp();
                if (DateTime.UtcNow >= deadline)
                {
                    break;
                }
                Thread.Sleep(500);
            }
        }

        throw new ToolException("Mathcad " + (started ? "window is up but COM did not answer: " : "COM did not answer: ") + lastError);
    }

    private static bool MappedFileExists(string winPath)
    {
        if (string.IsNullOrEmpty(winPath))
        {
            return false;
        }
        try
        {
            if (File.Exists(winPath))
            {
                return true;
            }
            if (winPath.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase))
            {
                string unix = "/" + winPath.Substring(3).Replace('\\', '/');
                return File.Exists(unix);
            }
        }
        catch
        {
            // fall through to false
        }
        return false;
    }

    private static JsonObject OpenWorksheet(string? path)
    {
        dynamic app = App();
        string target = "";
        if (!string.IsNullOrEmpty(path))
        {
            target = ToWinPath(path);
            if (!MappedFileExists(target))
            {
                throw new ToolException("worksheet file not found: " + path);
            }
        }
        dynamic? ws = app.Open(target);
        if (ws == null)
        {
            throw new ToolException("Open returned null for " + (target.Length == 0 ? "<new>" : target));
        }

        int count = (int)app.Worksheets.Count;
        int index = IndexOfWorksheet(app, ws, count - 1);
        int activeIndex = -1;
        dynamic? active = TryGetActiveWorksheet(app);
        if (active != null)
        {
            activeIndex = IndexOfWorksheet(app, active, -1);
        }
        return WorksheetInfo(ws, index, activeIndex == index);
    }

    private static JsonObject OpenWorksheetEx(JsonObject args)
    {
        dynamic app = App();
        string path = StrArg(args, "path") ?? "";
        string target = "";
        if (!string.IsNullOrEmpty(path))
        {
            target = ToWinPath(path);
            if (!MappedFileExists(target))
            {
                throw new ToolException("worksheet file not found: " + path);
            }
        }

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
        int activeIndex = -1;
        dynamic? active = TryGetActiveWorksheet(app);
        if (active != null)
        {
            activeIndex = IndexOfWorksheet(app, active, -1);
        }
        var info = WorksheetInfo(ws, index, activeIndex == index);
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
        return WorksheetInfo(active, idx, true);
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
                    throw new ToolException($"SetMatrixElement({r},{c}) failed: {DescribeException(ex)}");
                }
                if (erc != 0)
                {
                    elementErrors++;
                }
            }
        }

        if (elementErrors > 0)
        {
            // Never commit a partly filled matrix to the worksheet.
            return new JsonObject
            {
                ["ok"] = false,
                ["return_code"] = -1,
                ["rows"] = rows,
                ["columns"] = cols,
                ["units"] = units,
                ["element_errors"] = elementErrors,
                ["error"] = "one or more matrix elements could not be set; matrix not committed"
            };
        }

        int rc;
        try
        {
            rc = Convert.ToInt32(ws.SetMatrixValue(alias, matrix, units));
        }
        catch (Exception ex)
        {
            throw new ToolException("SetMatrixValue failed: " + DescribeException(ex));
        }
        return new JsonObject
        {
            ["ok"] = rc == 0,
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
            return new JsonObject { ["error"] = "no result (null)", ["matrix"] = null };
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
                    int nonFinite = 0;
                    for (int r = 0; r < rows; r++)
                    {
                        var row = new JsonArray();
                        for (int c = 0; c < cols; c++)
                        {
                            try
                            {
                                object?[] elementArgs = { r, c, 0.0 };
                                // GetMatrixElement's third COM parameter is by-ref;
                                // without ParameterModifier the out value never updates.
                                int erc = Convert.ToInt32(ComInvokeByRef(
                                    matrixObject, "GetMatrixElement", elementArgs,
                                    new[] { false, false, true }));
                                double v = Convert.ToDouble(elementArgs[2]);
                                if (erc != 0)
                                {
                                    elementErrors++;
                                    row.Add(null);
                                }
                                else
                                {
                                    var num = Number(v);
                                    if (num == null)
                                    {
                                        nonFinite++;
                                        row.Add(null);
                                    }
                                    else
                                    {
                                        row.Add(num);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                elementErrors++;
                                row.Add(null);
                                Log($"GetMatrixElement({r},{c}) failed: {DescribeException(ex)}");
                            }
                        }
                        values.Add(row);
                    }
                    info["values"] = values;
                    if (elementErrors > 0)
                    {
                        info["element_errors"] = elementErrors;
                    }
                    if (nonFinite > 0)
                    {
                        info["non_finite_elements"] = nonFinite;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            info["matrix_error"] = DescribeException(ex);
            Log("MatrixResultInfo failed: " + DescribeException(ex));
        }

        return info;
    }

    private static string RequiredItemString(JsonObject item, int itemIndex)
    {
        if (!item.TryGetPropertyValue("value", out var valNode) || valNode == null)
        {
            throw new ToolException($"items[{itemIndex}].value is required");
        }
        if (valNode is JsonValue v && v.TryGetValue<string>(out var s))
        {
            return s;
        }
        throw new ArgException($"items[{itemIndex}].value must be a string");
    }

    private static JsonObject SetValues(JsonObject args)
    {
        var ws = WorksheetAt(args);
        var itemsNode = args["items"] as JsonArray
                        ?? throw new ToolException("items must be an array");
        int timeout = IntArg(args, "timeout_seconds", 10);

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
                    string value = RequiredItemString(item, itemIndex);
                    setter.AddStringValue(alias, value);
                    break;
                }
                case "sexpr":
                case "s-expr":
                {
                    string value = RequiredItemString(item, itemIndex);
                    setter.AddSExprValue(alias, value);
                    break;
                }
                case "matrix":
                {
                    if (!item.TryGetPropertyValue("value", out var matrixValue) || matrixValue == null)
                    {
                        throw new ToolException($"items[{itemIndex}].value is required");
                    }
                    var data = ParseMatrix2D(matrixValue, out int rows, out int cols);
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
            if (_eventsSubscribed && _eventSink != null && _eventSink.Enabled)
            {
                // Already registered: InitializeEvents2 again would deliver duplicates.
                return new JsonObject
                {
                    ["ok"] = true,
                    ["return_code"] = 0,
                    ["subscribed"] = true,
                    ["enabled"] = true,
                    ["pending"] = EventBus.PendingCount
                };
            }
            if (_eventSink == null)
            {
                _eventSink = new MathcadEventSink();
            }
            _eventSink.Enabled = true;
            int rc = Convert.ToInt32(app.InitializeEvents2(_eventSink, true));
            _eventsSubscribed = rc == 0;
            if (!_eventsSubscribed)
            {
                _eventSink.Enabled = false;
            }
            return new JsonObject
            {
                ["ok"] = rc == 0,
                ["return_code"] = rc,
                ["subscribed"] = _eventsSubscribed,
                ["enabled"] = true,
                ["pending"] = EventBus.PendingCount
            };
        }

        ResetEvents();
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
                Log($"UnsubscribeEvent({code}) failed: {DescribeException(ex)}");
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
        int activeIndex = -1;
        dynamic? active = TryGetActiveWorksheet(app);
        if (active != null)
        {
            activeIndex = IndexOfWorksheet(app, active, -1);
        }
        var list = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            dynamic ws = sheets.Item(i);
            list.Add(WorksheetInfo(ws, i, i == activeIndex));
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
        int errorCode = 0;
        bool hasErrorCode = false;
        try
        {
            errorCode = Convert.ToInt32(result.ErrorCode);
            info["error_code"] = errorCode;
            hasErrorCode = true;
        }
        catch (Exception ex)
        {
            info["error"] = "ErrorCode read failed: " + DescribeException(ex);
        }
        int resultType = -1;
        bool hasResultType = false;
        try
        {
            resultType = Convert.ToInt32(result.ResultType);
            info["result_type"] = resultType;
            hasResultType = true;
        }
        catch (Exception ex)
        {
            if (!hasErrorCode)
            {
                info["error"] = "ResultType read failed: " + DescribeException(ex);
            }
        }
        try
        {
            string? units = result.Units;
            info["units"] = units ?? "";
        }
        catch { }

        if (hasErrorCode && errorCode != 0)
        {
            return info;
        }
        if (!hasResultType)
        {
            return info;
        }

        // ValueResultTypes: None=0, Real=1, String=2, Matrix=3.
        if (resultType == 1)
        {
            try
            {
                double real = Convert.ToDouble(result.RealResult);
                var num = Number(real);
                info["real"] = num;
                if (num == null)
                {
                    info["non_finite"] = true;
                }
            }
            catch (Exception ex)
            {
                info["real"] = null;
                info["error"] = "RealResult read failed: " + DescribeException(ex);
            }
        }
        else if (resultType == 2)
        {
            try
            {
                string? s = result.StringResult;
                info["string"] = s is null ? null : JsonValue.Create(s);
            }
            catch (Exception ex)
            {
                info["string"] = null;
                info["error"] = "StringResult read failed: " + DescribeException(ex);
            }
        }
        else if (resultType == 3)
        {
            var matrixInfo = MatrixResultInfo(result);
            foreach (var kv in matrixInfo)
            {
                info[kv.Key] = kv.Value?.DeepClone();
            }
        }
        else
        {
            info["error"] = "no value result (result_type None)";
        }
        return info;
    }

    // Reflection late-binding bypasses the DLR's ITypeInfo scan, which fails
    // with TYPE_E_ELEMENTNOTFOUND on the Matrix proxy interface under Wine.
    private static object? ComInvoke(object target, string name, params object?[] args) =>
        InvokeReflected(target, name, BindingFlags.InvokeMethod, args);

    private static object? ComGet(object target, string name) =>
        InvokeReflected(target, name, BindingFlags.GetProperty, null);

    private static object? ComInvokeByRef(object target, string name, object?[] args, bool[] byRef)
    {
        var modifiers = new ParameterModifier(args.Length);
        for (int i = 0; i < byRef.Length && i < args.Length; i++)
        {
            if (byRef[i])
            {
                modifiers[i] = true;
            }
        }
        try
        {
            return target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target,
                args, new[] { modifiers }, null, null);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    private static object? InvokeReflected(object target, string name, BindingFlags flags, object?[]? args)
    {
        try
        {
            return target.GetType().InvokeMember(name, flags, null, target, args);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
    }

    // ---------------------------------------------------------------- args

    private static string? StrArg(JsonObject args, string key)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return null;
        }
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            return s;
        }
        throw new ArgException(key + " must be a string");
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
        if (node is not JsonValue v)
        {
            throw new ArgException(key + " must be an integer");
        }
        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }
        if (v.TryGetValue<long>(out var l))
        {
            if (l >= int.MinValue && l <= int.MaxValue)
            {
                return (int)l;
            }
            throw new ArgException(key + " is out of range");
        }
        if (v.TryGetValue<double>(out var d))
        {
            if (!double.IsFinite(d) || Math.Abs(d - Math.Round(d)) > 0)
            {
                throw new ArgException(key + " must be an integer");
            }
            if (d < int.MinValue || d > int.MaxValue)
            {
                throw new ArgException(key + " is out of range");
            }
            return (int)d;
        }
        throw new ArgException(key + " must be an integer");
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
                if (!double.IsFinite(d))
                {
                    throw new ArgException(what + " must be a finite number");
                }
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
        }
        throw new ArgException(what + " must be a number");
    }

    private static bool BoolArg(JsonObject args, string key, bool def)
    {
        if (!args.TryGetPropertyValue(key, out var node) || node == null)
        {
            return def;
        }
        if (node is JsonValue v && v.TryGetValue<bool>(out var b))
        {
            return b;
        }
        throw new ArgException(key + " must be a boolean");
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

    private static JsonNode? Number(double value) =>
        double.IsFinite(value)
            ? JsonValue.Create(value)
            : null;

    private static string DescribeException(Exception? ex)
    {
        if (ex == null)
        {
            return "unknown error";
        }
        while (ex is TargetInvocationException tie && tie.InnerException != null)
        {
            ex = tie.InnerException;
        }
        string hex = "0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture);
        if (ex is COMException)
        {
            string message = ex.Message ?? "";
            if (message.IndexOf(hex, StringComparison.OrdinalIgnoreCase) < 0)
            {
                message += " (HRESULT " + hex + ")";
            }
            return "COMException: " + message;
        }
        if (ex is ArgumentException or FileNotFoundException or IOException)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
        return ex.GetType().Name + ": " + ex.Message;
    }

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
        """{"type":"integer","description":"0-based worksheet index (default: active worksheet)"}""";

    private const string WorksheetNameSchema =
        """{"type":"string","description":"worksheet name or full path (default: active worksheet)"}""";

    private const string SaveSchema =
        """{"type":"string","enum":["save","prompt","discard"],"description":"default discard"}""";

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
         "Report running state, pid, version, worksheet count and active worksheet; each worksheet info carries active.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_launch",
         "Start Mathcad if needed and attach via COM in timeout_seconds (default 120); returns {ok, started, version, worksheets}.",
         """{"type":"object","properties":{"timeout_seconds":{"type":"integer","description":"seconds to wait (default 120)"}}}"""),
        ("mathcad_open",
         "Open worksheet (.mcdx/.mctx) or create untitled if path omitted; Linux / -> Z:\\; returns worksheet info incl. active.",
         """{"type":"object","properties":{"path":{"type":"string","description":"worksheet path; omit or empty for a new untitled worksheet"}}}"""),
        ("mathcad_open_ex",
         "Open with OpenEx WorksheetReadonlyOptions (e.g. FileLocationHistoryDisabled); returns worksheet info plus optionResults.",
         """{"type":"object","properties":{"path":{"type":"string","description":"worksheet path; omit or empty for new"},"options":{"type":"object","description":"map of option name to bool/int value"}}}"""),
        ("mathcad_list_worksheets",
         "List open worksheets with index, name, title, fullName, modified, readOnly, active and worksheet settings.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_visible",
         "Read Application.Visible, or set it when visible is given; returns {ok, visible, changed}.",
         """{"type":"object","properties":{"visible":{"type":"boolean","description":"true to show the Mathcad window, false to hide it"}}}"""),
        ("mathcad_active_worksheet",
         "Return info about the active worksheet, or {active:null} when none is active.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_close_all",
         "Close all worksheets (save=save|prompt|discard, default discard); returns {ok, closed, remaining}.",
         """{"type":"object","properties":{"save":""" + SaveSchema + """}}"""),
        ("mathcad_activate",
         "Bring a worksheet to the front; index/worksheet default to active. Returns {ok}.",
         WsSchema()),
        ("mathcad_close",
         "Close worksheet; index/worksheet default active, save defaults discard. Returns {ok, closed}.",
         WsSchema("\"save\":" + SaveSchema)),
        ("mathcad_save",
         "Save a worksheet in place; index/worksheet default to active. Returns {ok}.",
         WsSchema()),
        ("mathcad_save_as",
         "Save worksheet under path (.mcdx/.mctx); index/worksheet default active. Returns {ok, path}.",
         WsSchema("\"path\":{\"type\":\"string\"}", "path")),
        ("mathcad_recalculate",
         "Recalculate the worksheet (Synchronize); index/worksheet default active. Returns {ok}.",
         WsSchema()),
        ("mathcad_pause",
         "Pause worksheet calculation; index/worksheet default active. Returns {ok}.",
         WsSchema()),
        ("mathcad_resume",
         "Resume worksheet calculation; index/worksheet default active. Returns {ok}.",
         WsSchema()),
        ("mathcad_set_title",
         "Set worksheet title; index/worksheet default active. Returns {ok}.",
         WsSchema("\"title\":{\"type\":\"string\"}", "title")),
        ("mathcad_set_calculation_timeout",
         "Set DefaultCalculationTimeout (seconds); index/worksheet default active. Returns {ok, seconds}.",
         WsSchema("\"seconds\":{\"type\":\"integer\"}", "seconds")),
        ("mathcad_inputs",
         "List input-control aliases; index/worksheet default active. Returns {count, aliases}.",
         WsSchema()),
        ("mathcad_outputs",
         "List output-control aliases; index/worksheet default active. Returns {count, aliases}.",
         WsSchema()),
        ("mathcad_set_value",
         "Set numeric value on an input-control alias (needs Input region); default active. Returns {ok, return_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"value\":{\"type\":\"number\"},\"units\":{\"type\":\"string\"}", "alias,value")),
        ("mathcad_get_value",
         "Read output-control value by alias (needs Output region); default active. Returns real/string/units/error_code.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_value_as",
         "Read output-control value by alias in units (needs Output region); default active. Returns {units, real, error_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"units\":{\"type\":\"string\"}", "alias,units")),
        ("mathcad_get_input_value",
         "Read input-control value by alias; default active sheet. Returns real/string/units/error_code.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_string",
         "Set string value on input-control alias (needs Input region); default active. Returns {ok, return_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"value\":{\"type\":\"string\"}", "alias,value")),
        ("mathcad_get_string",
         "Read output-control string by alias; default active sheet. Returns {value}; null + error when absent.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_sexpr",
         "Set S-expression on input-control alias (needs Input region); default active. Returns {ok, return_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"expr\":{\"type\":\"string\"}", "alias,expr")),
        ("mathcad_get_sexpr",
         "Read output-control S-expression by alias; default active sheet. Returns {value}; null + error when absent.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_set_matrix",
         "Set numeric matrix on input-control alias; default active. Returns {ok, return_code, rows, columns, element_errors}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"values\":{\"type\":\"array\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"number\"}}},\"units\":{\"type\":\"string\"}", "alias,values")),
        ("mathcad_get_matrix",
         "Read output-control matrix by alias; default active. Returns {rows, columns, values, error_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_input_matrix",
         "Read input-control matrix by alias; default active. Returns {rows, columns, values, error_code}.",
         WsSchema("\"alias\":{\"type\":\"string\"}", "alias")),
        ("mathcad_get_matrix_as",
         "Read output-control matrix by alias in units; default active. Returns {rows, columns, values, units}.",
         WsSchema("\"alias\":{\"type\":\"string\"},\"units\":{\"type\":\"string\"}", "alias,units")),
        ("mathcad_set_values",
         "Batch-set input controls by alias (real/string/sexpr/matrix), timeout_seconds default 10; returns per-item codes.",
         WsSchema("\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"alias\":{\"type\":\"string\"},\"type\":{\"type\":\"string\",\"enum\":[\"real\",\"string\",\"sexpr\",\"matrix\"]},\"value\":{},\"units\":{\"type\":\"string\"}},\"required\":[\"alias\",\"type\",\"value\"]}},\"timeout_seconds\":{\"type\":\"integer\",\"description\":\"seconds passed to SetValues (default 10; -1 waits indefinitely)\"}", "items")),
        ("mathcad_subscribe_events",
         "Register/unregister IMathcadPrimeEvents2 sink; enabled defaults true. Returns {ok, return_code, subscribed, enabled}.",
         """{"type":"object","properties":{"enabled":{"type":"boolean","description":"true to subscribe (default), false to unsubscribe"}}}"""),
        ("mathcad_events_poll",
         "Drain queued Mathcad events (max default 100). Returns {count, subscribed, pending, dropped, events}.",
         """{"type":"object","properties":{"max":{"type":"integer","description":"maximum events to return (default 100)"}}}"""),
        ("mathcad_mcdx_info",
         "Read a .mcdx/.mctx package with no Mathcad running: entries, core props, calculation settings, region counts.",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
        ("mathcad_mcdx_regions",
         "Read worksheet.xml regions from a .mcdx/.mctx (id, type, label, content, refs, geometry); no Mathcad needed.",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
        ("mathcad_mcdx_results",
         "Read cached results from a .mcdx/.mctx (values, errors, warnings, traces); no Mathcad needed.",
         """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""),
        ("mathcad_quit",
         "Close all worksheets (save default discard) then quit; never force-kills if a close failed or prompt pending.",
         """{"type":"object","properties":{"save":""" + SaveSchema + """}}"""),
        ("mathcad_kill",
         "Force-terminate Mathcad Prime and its process tree; unsaved work is lost. Returns {ok, killed}.",
         """{"type":"object","properties":{}}"""),
        ("mathcad_workspace_create",
         "Create worksheet, save to path (optional) and set title; returns {index, name, fullName, title, active}.",
         """{"type":"object","properties":{"path":{"type":"string","description":"optional .mcdx/.mctx path to save the new worksheet to"},"title":{"type":"string","description":"optional title; default file name without extension, else Untitled"}}}"""),
        ("mathcad_help",
         "Return a short cheat sheet of tools, defaults, active-worksheet addressing and typical workflow.",
         """{"type":"object","properties":{}}"""),
    };

    private static bool IsKnownTool(string name)
    {
        foreach (var (toolName, _, _) in ToolDefs)
        {
            if (string.Equals(toolName, name, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ToolException : Exception
    {
        public ToolException(string message) : base(message)
        {
        }
    }

    // Wrong argument type/value: reported as JSON-RPC -32602 (audit 1/23/25).
    private sealed class ArgException : Exception
    {
        public ArgException(string message) : base(message)
        {
        }
    }
}
