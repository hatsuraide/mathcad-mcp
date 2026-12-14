// COM event sink for Mathcad Prime's IMathcadPrimeEvents2 interface.
//
// Mathcad expects the client to implement the interface with the exact GUID
// and vtable order declared in Ptc.MathcadPrime.Automation.dll. Only the
// document name(s) and scalar flags are copied into the local event queue;
// interface-pointer arguments (inputs/outputs/states/setter) are accepted as
// raw pointers because the event payload is already reported by the names.

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MathcadMcp;

[ComVisible(true)]
[Guid("A0ECA09F-83C8-4536-B841-A33D981FBAFA")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMathcadPrimeEvents2
{
    void OnWorksheetSaved([MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg);

    void OnWorksheetClosed(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg);

    void OnWorksheetModified(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg,
        [MarshalAs(UnmanagedType.VariantBool)] bool isModifiedArg);

    void OnWorksheetRenamed(
        [MarshalAs(UnmanagedType.BStr)] string? previousFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? currentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? previousDocNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? currentDocNameArg);

    void OnWorksheetInputsOutputsSelected(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg,
        IntPtr inputsArg,
        IntPtr outputsArg);

    void OnExit();

    void OnWorksheetStatesGenerated(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg,
        int operationsArg,
        IntPtr itemsStatesArg,
        IntPtr conflictsArg);

    void OnWorksheetStatesGenerating(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg,
        int operationsArg,
        IntPtr itemsStatesArg,
        IntPtr conflictsArg);

    void OnWorksheetRequestToUpdateInputs(
        [MarshalAs(UnmanagedType.BStr)] string? documentFullNameArg,
        [MarshalAs(UnmanagedType.BStr)] string? documentNameArg,
        IntPtr setterArg);
}

internal static class EventBus
{
    public const int Capacity = 500;
    public static readonly object Gate = new();
    public static readonly Queue<JsonObject> Queue = new();
    public static long Seq;
    public static int Dropped;

    public static void Reset()
    {
        lock (Gate)
        {
            Queue.Clear();
            Seq = 0;
            Dropped = 0;
        }
    }

    public static JsonArray Poll(int max)
    {
        var result = new JsonArray();
        lock (Gate)
        {
            int take = Math.Max(0, Math.Min(max, Queue.Count));
            for (int i = 0; i < take; i++)
            {
                result.Add(Queue.Dequeue());
            }
        }
        return result;
    }

    public static int PendingCount
    {
        get
        {
            lock (Gate)
            {
                return Queue.Count;
            }
        }
    }
}

[ComVisible(true)]
[Guid("7E6A2E5C-2F44-4E9A-B6F1-1B0E9E7F0001")]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IMathcadPrimeEvents2))]
public sealed class MathcadEventSink : IMathcadPrimeEvents2
{
    public volatile bool Enabled = true;

    private static void Add(string kind, params (string key, object? value)[] fields)
    {
        try
        {
            lock (EventBus.Gate)
            {
                if (EventBus.Queue.Count >= EventBus.Capacity)
                {
                    EventBus.Queue.Dequeue();
                    EventBus.Dropped++;
                }
                var ev = new JsonObject
                {
                    ["seq"] = ++EventBus.Seq,
                    ["time"] = DateTime.UtcNow.ToString("o"),
                    ["type"] = kind
                };
                foreach (var (key, value) in fields)
                {
                    ev[key] = value switch
                    {
                        null => null,
                        bool b => JsonValue.Create(b),
                        int i => JsonValue.Create(i),
                        long l => JsonValue.Create(l),
                        string s => JsonValue.Create(s),
                        _ => JsonValue.Create(value.ToString())
                    };
                }
                EventBus.Queue.Enqueue(ev);
            }
        }
        catch
        {
            // Never let an exception cross the COM callback boundary.
        }
    }

    private static string S(string? value) => value ?? "";

    public void OnWorksheetSaved(string? documentFullNameArg)
    {
        if (Enabled) Add("OnWorksheetSaved", ("fullName", S(documentFullNameArg)));
    }

    public void OnWorksheetClosed(string? documentFullNameArg, string? documentNameArg)
    {
        if (Enabled)
            Add("OnWorksheetClosed",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)));
    }

    public void OnWorksheetModified(string? documentFullNameArg, string? documentNameArg, bool isModifiedArg)
    {
        if (Enabled)
            Add("OnWorksheetModified",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)),
                ("modified", isModifiedArg));
    }

    public void OnWorksheetRenamed(string? previousFullNameArg, string? currentFullNameArg,
        string? previousDocNameArg, string? currentDocNameArg)
    {
        if (Enabled)
            Add("OnWorksheetRenamed",
                ("previousFullName", S(previousFullNameArg)),
                ("currentFullName", S(currentFullNameArg)),
                ("previousName", S(previousDocNameArg)),
                ("currentName", S(currentDocNameArg)));
    }

    public void OnWorksheetInputsOutputsSelected(string? documentFullNameArg, string? documentNameArg,
        IntPtr inputsArg, IntPtr outputsArg)
    {
        if (Enabled)
            Add("OnWorksheetInputsOutputsSelected",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)),
                ("hasInputs", inputsArg != IntPtr.Zero),
                ("hasOutputs", outputsArg != IntPtr.Zero));
    }

    public void OnExit()
    {
        if (Enabled) Add("OnExit");
    }

    public void OnWorksheetStatesGenerated(string? documentFullNameArg, string? documentNameArg,
        int operationsArg, IntPtr itemsStatesArg, IntPtr conflictsArg)
    {
        if (Enabled)
            Add("OnWorksheetStatesGenerated",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)),
                ("operations", operationsArg),
                ("hasItemsStates", itemsStatesArg != IntPtr.Zero),
                ("hasConflicts", conflictsArg != IntPtr.Zero));
    }

    public void OnWorksheetStatesGenerating(string? documentFullNameArg, string? documentNameArg,
        int operationsArg, IntPtr itemsStatesArg, IntPtr conflictsArg)
    {
        if (Enabled)
            Add("OnWorksheetStatesGenerating",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)),
                ("operations", operationsArg),
                ("hasItemsStates", itemsStatesArg != IntPtr.Zero),
                ("hasConflicts", conflictsArg != IntPtr.Zero));
    }

    public void OnWorksheetRequestToUpdateInputs(string? documentFullNameArg, string? documentNameArg,
        IntPtr setterArg)
    {
        if (Enabled)
            Add("OnWorksheetRequestToUpdateInputs",
                ("fullName", S(documentFullNameArg)),
                ("name", S(documentNameArg)),
                ("hasSetter", setterArg != IntPtr.Zero));
    }
}
