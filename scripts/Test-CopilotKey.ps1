# Run in Windows PowerShell in the interactive desktop session.
# This temporary Raw Input observer never registers a hotkey or consumes input.
[CmdletBinding()]
param([ValidateRange(5,600)][int]$Seconds = 120, [string]$OutputFile)

$ErrorActionPreference = 'Stop'
Add-Type -ReferencedAssemblies System.Windows.Forms -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed class TitaniumKeyProbe : NativeWindow, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct Device { public ushort Page, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public uint Type, Size; public IntPtr Device, Param; }
    [StructLayout(LayoutKind.Sequential)]
    struct Packet {
        public Header Header;
        public ushort Scan, Flags, Reserved, Key;
        public uint Message, Extra;
    }
    [DllImport("user32", SetLastError=true)]
    static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
    [DllImport("user32")]
    static extern uint GetRawInputData(IntPtr handle, uint command, out Packet packet, ref uint size, uint headerSize);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32", CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr hwnd);

    // Remember only modifier make codes and print only candidate Copilot gestures.
    // A device handle distinguishes reports from different attached keyboards.
    sealed class Gesture {
        public readonly Dictionary<int,string> Modifiers = new Dictionary<int,string>();
        public ushort Trigger;
        public bool Reporting;
    }
    readonly Dictionary<IntPtr,Gesture> gestures = new Dictionary<IntPtr,Gesture>();
    readonly Timer timer = new Timer();
    readonly Stopwatch watch = Stopwatch.StartNew();
    long observeUntil;
    string lastState;

    TitaniumKeyProbe(int seconds) {
        CreateHandle(new CreateParams { Caption = "Mercury physical key diagnostic" });
        Register(0x100, Handle); // RIDEV_INPUTSINK, without RIDEV_NOLEGACY
        timer.Interval = 50;
        timer.Tick += delegate {
            if (watch.ElapsedMilliseconds <= observeUntil) Observe();
            if (watch.Elapsed.TotalSeconds >= seconds) Application.ExitThread();
        };
        timer.Start();
    }
    static void Register(uint flags, IntPtr target) {
        var device = new Device { Page=1, Usage=6, Flags=flags, Target=target };
        if (!RegisterRawInputDevices(new[]{device}, 1, (uint)Marshal.SizeOf(typeof(Device))))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    void Observe() {
        var foreground = GetForegroundWindow();
        var overlay = FindWindow(null, "Mercury Search");
        int pid;
        GetWindowThreadProcessId(foreground, out pid);
        var owner = "other";
        try { using (var p = Process.GetProcessById(pid)) {
            if (p.ProcessName == "SearchHost" || p.ProcessName == "StartMenuExperienceHost" ||
                p.ProcessName == "Titanium" || p.ProcessName == "Titanium.Search") owner = p.ProcessName;
        }} catch (ArgumentException) {}
        var state = "foreground=" + owner + " workspace_processes=" + Process.GetProcessesByName("Titanium").Length + " overlay=" +
            (overlay != IntPtr.Zero && IsWindowVisible(overlay) ? "visible" : "hidden");
        if (state != lastState) { Console.WriteLine("{0,7} ms {1}", watch.ElapsedMilliseconds, state); lastState = state; }
    }
    void Record(Packet packet) {
        if (packet.Header.Type != 1 || packet.Header.Device == IntPtr.Zero) return;
        Gesture g;
        if (!gestures.TryGetValue(packet.Header.Device, out g))
            gestures.Add(packet.Header.Device, g = new Gesture());
        var key = packet.Key;
        var up = (packet.Flags & 1) != 0;
        var modifier = key == 0x5b || key == 0x5c || key == 0x10 || key == 0x11 || key == 0x12;
        var trigger = key == 0x86 || key == 0xaa || ((key == 0x43 || key == 0x53) &&
            (g.Modifiers.ContainsKey(0x5b) || g.Modifiers.ContainsKey(0x5c)));
        if (!(modifier || trigger || (g.Reporting && key == g.Trigger))) return;
        var identity = key == 0x5b || key == 0x5c ? key : (key << 16) | (packet.Scan << 2) | (packet.Flags & 2);
        var line = String.Format("{0,7} ms device={1:X} VK=0x{2:X2} scan=0x{3:X2} flags=0x{4:X2} {5}",
            watch.ElapsedMilliseconds, packet.Header.Device.ToInt64(), key, packet.Scan, packet.Flags, up ? "up" : "down");
        if (modifier && !up && !g.Modifiers.ContainsKey(identity)) g.Modifiers.Add(identity, line);
        if (!modifier && !up && trigger && !g.Reporting) {
            foreach (var held in g.Modifiers.Values) Console.WriteLine(held);
            g.Trigger = key; g.Reporting = true; lastState = null;
            observeUntil = watch.ElapsedMilliseconds + 3000;
        }
        if (g.Reporting) { Console.WriteLine(line); Observe(); }
        if (modifier && up) g.Modifiers.Remove(identity);
        if (up && key == g.Trigger) g.Trigger = 0;
        if (g.Trigger == 0 && g.Modifiers.Count == 0) g.Reporting = false;
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x00ff) {
            Packet packet;
            uint size = (uint)Marshal.SizeOf(typeof(Packet));
            if (GetRawInputData(m.LParam, 0x10000003, out packet, ref size, (uint)Marshal.SizeOf(typeof(Header))) == size)
                Record(packet);
        }
        base.WndProc(ref m);
    }
    public void Dispose() { timer.Dispose(); Register(1, IntPtr.Zero); DestroyHandle(); }
    public static void Run(int seconds) {
        using (var probe = new TitaniumKeyProbe(seconds)) {
            Console.WriteLine("READY for a physical Copilot tap ({0} seconds).", seconds);
            Application.Run();
        }
        Console.WriteLine("Capture ended.");
    }
}
'@
if ($OutputFile) {
    $writer = [IO.StreamWriter]::new($OutputFile, $false)
    $writer.AutoFlush = $true
    $previous = [Console]::Out
    try {
        [Console]::SetOut($writer)
        [TitaniumKeyProbe]::Run($Seconds)
    } finally {
        [Console]::SetOut($previous)
        $writer.Dispose()
    }
} else {
    [TitaniumKeyProbe]::Run($Seconds)
}
