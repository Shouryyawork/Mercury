using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Foldwell.Search;

internal enum Activation { Standby = 1, Search = 2, Copilot, Settings, Diagnostics, Assistant }
internal readonly record struct Shortcut(uint Modifiers, uint VirtualKey)
{
    internal static Shortcut? Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[^1].Length == 0 || char.IsDigit(parts[^1][0]) ||
            !Enum.TryParse<Key>(parts[^1], true, out var key) ||
            key is not (>= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.F1 and <= Key.F24 or Key.Space))
            return null;
        uint mask = 0;
        foreach (var part in parts[..^1])
        {
            uint flag = part.ToLowerInvariant() switch { "alt" => 1, "ctrl" => 2, "shift" => 4, "win" => 8, _ => 0 };
            if (flag == 0 || (flag & mask) != 0) return null;
            mask |= flag;
        }
        return (mask & 11) == 0 ? null : new(mask | 0x4000, (uint)KeyInterop.VirtualKeyFromKey(key));
    }
}

internal sealed class LauncherActivation : IDisposable
{
    private const int Hotkey = 1;
    private const int CopilotMessage = 0x8001;
    private const int HotkeyMessage = 0x0312;
    private readonly HwndSource source;
    private readonly string name;
    private readonly uint message;
    private readonly Action<Activation, long> invoke;
    private int activeHotkey;
    private Shortcut? registeredShortcut;

    internal string HotkeyStatus { get; private set; } = "Unregistered";
    internal string CopilotStatus { get; private set; } = "Unpackaged";
    internal LauncherActivation(string suffix, Action<Activation, long> invoke)
    {
        StopStandby(suffix);
        name = Name(suffix);
        this.invoke = invoke;
        message = RegisterWindowMessage(name);
        // Keep a hidden top-level HWND available to the Copilot fast path and RegisterHotKey.
        source = new HwndSource(new HwndSourceParameters(name) { WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 });
        source.AddHook(HandleMessage);
#if MERCURY_COPILOT
        var chars = 0;
        if (suffix == "CurrentUser" && GetCurrentPackageFullName(ref chars, null) == 122)
        {
            CopilotStatus = RegisterCopilot(source.Handle) ? "Fast-path window registered · hardware unverified" :
                "Packaged · URI activation only";
        }
#else
        CopilotStatus = "Universal keyboard preset";
#endif
    }

    internal bool Register(string value)
    {
        if (Shortcut.Parse(value) is not { } keys) return false;
        if (keys == registeredShortcut)
        {
            HotkeyStatus = value;
            return true;
        }
        // Register the replacement before releasing the old shortcut.
        var next = activeHotkey == Hotkey ? Hotkey + 1 : Hotkey;
        if (!RegisterHotKey(source.Handle, next, keys.Modifiers, keys.VirtualKey))
        {
            if (activeHotkey == 0) HotkeyStatus = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return false;
        }
        if (activeHotkey != 0) UnregisterHotKey(source.Handle, activeHotkey);
        activeHotkey = next;
        registeredShortcut = keys;
        HotkeyStatus = value;
        return true;
    }

    private static void StopStandby(string suffix)
    {
        if (!EventWaitHandle.TryOpenExisting(@"Local\Titanium.Stop." + suffix, out var stop)) return;
        using (stop)
        {
            if (!EventWaitHandle.TryOpenExisting(@"Local\Titanium.Released." + suffix, out var released)) return;
            using (released) { stop.Set(); released.WaitOne(2000); }
        }
    }

    private nint HandleMessage(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        Activation? action = null;
        if (msg == HotkeyMessage && activeHotkey != 0 && w == activeHotkey)
            action = Activation.Search;
        else if (msg == CopilotMessage && w == 0)
            action = Activation.Copilot;
        else if (msg == message && w >= (int)Activation.Search && w <= (int)Activation.Assistant)
            action = (Activation)(int)w;
        if (action is not { } activation) return 0;
        var received = msg == message && l > 0 && l <= Stopwatch.GetTimestamp() &&
            Stopwatch.GetElapsedTime(l) < TimeSpan.FromSeconds(5) ? (long)l : Stopwatch.GetTimestamp();
        handled = true;
        SearchDiagnostics.Log("Information", msg == message ? "Search IPC" : "Hotkey",
            msg == message ? activation.ToString() : msg == CopilotMessage ? "Copilot fast path" : "Registered shortcut");
        source.Dispatcher.BeginInvoke(new Action(() => invoke(activation, received)), System.Windows.Threading.DispatcherPriority.Input);
        return 1;
    }

    internal static bool Forward(string suffix, Activation activation)
    {
        var name = Name(suffix);
        var hwnd = FindWindow(null, name);
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out var process);
        AllowSetForegroundWindow(process);
        return PostMessage(hwnd, RegisterWindowMessage(name), (nint)activation, (nint)Stopwatch.GetTimestamp());
    }

    private static string Name(string suffix) => "Titanium.Search.Activation.9CA530D3." + suffix;

    private static bool RegisterCopilot(nint hwnd)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) < 0) return false;
        try
        {
            var key = new PropertyKey { Format = new("38652BCA-4329-4E74-86F9-39CF29345EEA"), Id = 2 };
            var value = new PropVariant { Type = 23, Value = CopilotMessage };
            return store.SetValue(ref key, ref value) >= 0 && store.Commit() >= 0;
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    public void Dispose()
    {
        if (activeHotkey != 0) UnregisterHotKey(source.Handle, activeHotkey);
        source.RemoveHook(HandleMessage);
        source.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint i, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid iid, out IPropertyStore store);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetCurrentPackageFullName(ref int size, string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? windowClass, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
}
