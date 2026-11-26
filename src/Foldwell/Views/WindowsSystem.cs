using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using Foldwell.Storage;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using Windows.Devices.Radios;
using Windows.Media.Control;

namespace Foldwell.Views;

internal enum SystemOperation { Status, Display, Volume, Brightness, Theme, Radio, Media, Power, AppVolume, Timer, Reminder, Setting, Battery }

internal sealed record SystemCommand(SystemOperation Operation, string Target = "", int? Value = null)
{
    internal string Label => Operation switch
    {
        SystemOperation.Status => "System information",
        SystemOperation.Battery => "Battery level",
        SystemOperation.Display => "Display information",
        SystemOperation.AppVolume => $"Set {Target} volume to {Value}%",
        SystemOperation.Volume or SystemOperation.Brightness => Value is null ? $"{Operation} level" : $"Set {Operation} to {Value}%",
        SystemOperation.Theme => $"Set {Target} mode",
        SystemOperation.Radio => Value is null ? $"{Target} state" : $"Turn {Target} {(Value == 1 ? "on" : "off")}",
        SystemOperation.Media => $"Media {Target}",
        SystemOperation.Power => Target.Length == 0 ? "Power mode" : $"Set {Target} power mode",
        SystemOperation.Timer => $"Start a {Value}-minute timer",
        SystemOperation.Reminder => $"Set reminder: {Target}",
        SystemOperation.Setting => WindowsSettingsCatalog.Pages.FirstOrDefault(page => page.Page == Target).Name ?? "Windows Settings",
        _ => throw new ArgumentOutOfRangeException()
    };
}

internal static partial class WindowsSystem
{
    private const string ThemeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly List<DispatcherTimer> Timers = [];

    internal static SystemCommand? Parse(string input)
    {
        var text = input.Trim().ToLowerInvariant();
        if (text.StartsWith("open settings ", StringComparison.Ordinal) && WindowsSettingsCatalog.Contains(text[14..]))
            return new(SystemOperation.Setting, text[14..]);
        var match = LevelPattern().Match(text);
        if (match.Success)
            return int.TryParse(match.Groups[2].Value, out var value) && value <= 100
                ? new(match.Groups[1].Value == "volume" ? SystemOperation.Volume : SystemOperation.Brightness, Value: value) : null;
        match = AppLevelPattern().Match(text);
        if (match.Success)
            return int.TryParse(match.Groups[2].Value, out var volume) && volume <= 100
                ? new(SystemOperation.AppVolume, match.Groups[1].Value.Trim(), volume) : null;
        match = TimerPattern().Match(text);
        if (match.Success)
            return int.TryParse(match.Groups[1].Value, out var minutes) && minutes is >= 1 and <= 1440
                ? new(SystemOperation.Timer, Value: minutes) : null;
        match = ReminderPattern().Match(input.Trim());
        if (match.Success && TimeOnly.TryParseExact(match.Groups[1].Value, ["H:mm", "HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var reminder))
            return new(SystemOperation.Reminder, match.Groups[2].Value, reminder.Hour * 60 + reminder.Minute);
        return text switch
        {
            "system information" or "battery information" or "hardware information" => new(SystemOperation.Status),
            "battery level" or "battery percentage" or "what is my battery percentage" or "what is my battery level" => new(SystemOperation.Battery),
            "display information" => new(SystemOperation.Display),
            "volume level" or "system volume" => new(SystemOperation.Volume),
            "brightness level" or "screen brightness" => new(SystemOperation.Brightness),
            "dark mode" or "set dark mode" or "turn on dark mode" => new(SystemOperation.Theme, "dark"),
            "light mode" or "set light mode" or "turn on light mode" => new(SystemOperation.Theme, "light"),
            "wi-fi state" => new(SystemOperation.Radio, "Wi-Fi"),
            "bluetooth state" => new(SystemOperation.Radio, "Bluetooth"),
            "turn wi-fi on" or "turn wifi on" => new(SystemOperation.Radio, "Wi-Fi", 1),
            "turn wi-fi off" or "turn wifi off" => new(SystemOperation.Radio, "Wi-Fi", 0),
            "turn bluetooth on" => new(SystemOperation.Radio, "Bluetooth", 1),
            "turn bluetooth off" => new(SystemOperation.Radio, "Bluetooth", 0),
            "media play" or "media pause" or "media next" or "media previous" or "media status" => new(SystemOperation.Media, text[6..]),
            "power mode" => new(SystemOperation.Power),
            "set balanced power mode" => new(SystemOperation.Power, "balanced"),
            "set efficiency power mode" => new(SystemOperation.Power, "efficiency"),
            "set performance power mode" => new(SystemOperation.Power, "performance"),
            _ => null
        };
    }

    internal static async Task<string> ExecuteAsync(SystemCommand command, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return command.Operation switch
        {
            SystemOperation.Status => await Task.Run(Status, token),
            SystemOperation.Battery => $"Battery: {BatteryStatus()}.",
            SystemOperation.Display => $"{SystemParameters.PrimaryScreenWidth:0} × {SystemParameters.PrimaryScreenHeight:0} DIPs on the primary display.",
            SystemOperation.Volume => await Task.Run(() => Audio(command.Value, null, token), token),
            SystemOperation.AppVolume => await Task.Run(() => Audio(command.Value, command.Target, token), token),
            SystemOperation.Brightness => await Task.Run(() => Brightness(command.Value, token), token),
            SystemOperation.Theme => await Task.Run(() => SetTheme(command.Target, token), token),
            SystemOperation.Radio => await SetRadioAsync(command.Target, command.Value, token),
            SystemOperation.Media => await MediaAsync(command.Target, token),
            SystemOperation.Power => await Task.Run(() => Power(command.Target, token), token),
            SystemOperation.Timer => StartTimer(command.Value ?? 0),
            SystemOperation.Reminder => StartReminder(command.Target, command.Value ?? -1),
            SystemOperation.Setting when WindowsSettingsCatalog.Contains(command.Target) =>
                await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:" + command.Target))
                    ? $"Opened {command.Label}." : throw new IOException("Windows did not open the Settings page."),
            _ => throw new ArgumentException("Unknown Windows control.")
        };
    }

    internal static string[] AudioApps()
    {
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var sessions = endpoint.AudioSessionManager.Sessions;
        return Enumerable.Range(0, sessions.Count).Select(i =>
        {
            using var session = sessions[i];
            return ProcessName(session.GetProcessID);
        }).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
    }

    private static string? ProcessName(uint id)
    {
        if (id == 0 || id > int.MaxValue) return null;
        try { using var process = Process.GetProcessById((int)id); return process.ProcessName; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    private static string Audio(int? requested, string? app, CancellationToken token)
    {
        if (requested is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(requested));
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        token.ThrowIfCancellationRequested();
        if (app is null)
        {
            using var endpointVolume = endpoint.AudioEndpointVolume;
            if (requested is { } level) endpointVolume.MasterVolumeLevelScalar = level / 100f;
            return $"System volume is {endpointVolume.MasterVolumeLevelScalar:P0}{(endpointVolume.Mute ? " (muted)" : "")}.";
        }
        var sessions = endpoint.AudioSessionManager.Sessions;
        var levels = new List<float>();
        for (var i = 0; i < sessions.Count; i++)
        {
            using var session = sessions[i];
            if (!string.Equals(ProcessName(session.GetProcessID), app, StringComparison.OrdinalIgnoreCase)) continue;
            var volume = session.SimpleAudioVolume;
            if (requested is { } level) volume.Volume = level / 100f;
            levels.Add(volume.Volume);
        }
        if (levels.Count == 0) throw new IOException($"No audio session for {app} on the default output. Start playback in the app.");
        return $"{app} volume: {string.Join(", ", levels.Distinct().Select(level => level.ToString("P0")))}.";
    }

    private static string SetTheme(string mode, CancellationToken token)
    {
        var light = mode switch { "light" => 1, "dark" => 0, _ => throw new ArgumentException("Choose dark or light mode.") };
        using var key = Registry.CurrentUser.CreateSubKey(ThemeKey);
        token.ThrowIfCancellationRequested();
        key.SetValue("AppsUseLightTheme", light, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", light, RegistryValueKind.DWord);
        SendMessageTimeout(new nint(0xffff), 0x001A, 0, "ImmersiveColorSet", 2, 300, out _);
        return $"Windows theme is set to {mode}. Some apps use their own theme.";
    }

    private static async Task<string> SetRadioAsync(string name, int? value, CancellationToken token)
    {
        var kind = name switch { "Wi-Fi" => RadioKind.WiFi, "Bluetooth" => RadioKind.Bluetooth,
            _ => throw new ArgumentException("Choose Wi-Fi or Bluetooth.") };
        if (value is not (null or 0 or 1)) throw new ArgumentOutOfRangeException(nameof(value));
        if (value.HasValue && await Radio.RequestAccessAsync().AsTask(token) != RadioAccessStatus.Allowed)
            throw new IOException("Windows denied radio control. Open the connection settings to make the change.");
        var radios = (await Radio.GetRadiosAsync().AsTask(token)).Where(radio => radio.Kind == kind).ToArray();
        token.ThrowIfCancellationRequested();
        if (radios.Length == 0) throw new IOException($"No {name} radio is available.");
        foreach (var radio in radios)
            if (value is { } state && await radio.SetStateAsync(state == 1 ? RadioState.On : RadioState.Off) != RadioAccessStatus.Allowed)
                throw new IOException($"Windows declined the change for {radio.Name}.");
        return string.Join(Environment.NewLine, radios.Select(radio => $"{radio.Name}: {radio.State}"));
    }

    private static async Task<string> MediaAsync(string action, CancellationToken token)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token);
        var session = manager.GetCurrentSession() ?? throw new IOException("Windows has no current media session.");
        if (action == "status")
        {
            var media = await session.TryGetMediaPropertiesAsync().AsTask(token);
            return $"{media.Title} · {media.Artist} · {session.GetPlaybackInfo().PlaybackStatus}";
        }
        token.ThrowIfCancellationRequested();
        var success = action switch
        {
            "play" => await session.TryPlayAsync(),
            "pause" => await session.TryPauseAsync(),
            "next" => await session.TrySkipNextAsync(),
            "previous" => await session.TrySkipPreviousAsync(),
            _ => throw new ArgumentException("Unknown media command.")
        };
        return success ? $"Media command sent to {session.SourceAppUserModelId}." : throw new IOException("The media session declined the command.");
    }

    private static string Brightness(int? requested, CancellationToken token)
    {
        if (requested is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(requested));
        if (requested is { } level)
        {
            var started = false;
            Wmi(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE", item =>
            {
                object? method = null, args = null, result = null;
                try
                {
                    method = item.Methods_.Item("WmiSetBrightness");
                    args = ((dynamic)method).InParameters.SpawnInstance_();
                    ((dynamic)args).Properties_.Item("Timeout").Value = 0u;
                    ((dynamic)args).Properties_.Item("Brightness").Value = (byte)level;
                    if (!started) token.ThrowIfCancellationRequested();
                    started = true;
                    result = item.ExecMethod_("WmiSetBrightness", args);
                    return level.ToString(CultureInfo.InvariantCulture);
                }
                finally { Release(result); Release(args); Release(method); }
            });
        }
        var values = Wmi(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE",
            item => Convert.ToInt32(item.CurrentBrightness).ToString(CultureInfo.InvariantCulture));
        if (requested is { } expected && values.Any(value => value != expected.ToString(CultureInfo.InvariantCulture)))
            throw new IOException($"Windows reports a different panel brightness ({string.Join(", ", values.Select(value => value + "%"))}).");
        return $"Panel brightness: {string.Join(", ", values.Select(value => value + "%"))}.";
    }

    private static string Power(string mode, CancellationToken token)
    {
        var efficiency = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        var performance = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && GetSystemPowerStatus(out var source) && source.Ac is 0 or 1)
        {
            try
            {
                if (mode.Length > 0)
                {
                    var requested = mode switch
                    {
                        "balanced" => Guid.Empty, "efficiency" => efficiency, "performance" => performance,
                        _ => throw new ArgumentException("Unknown Windows power mode.")
                    };
                    token.ThrowIfCancellationRequested();
                    var write = source.Ac == 1 ? PowerSetUserConfiguredACPowerMode(ref requested) : PowerSetUserConfiguredDCPowerMode(ref requested);
                    if (write != 0) throw new Win32Exception((int)write);
                }
                Guid id;
                var read = source.Ac == 1 ? PowerGetUserConfiguredACPowerMode(out id) : PowerGetUserConfiguredDCPowerMode(out id);
                if (read == 0)
                {
                    var label = id == efficiency ? "Best power efficiency" : id == performance ? "Best performance" : id == Guid.Empty ? "Balanced" : id.ToString();
                    return $"Configured power mode: {label} ({(source.Ac == 1 ? "plugged in" : "on battery")}).";
                }
                if (mode.Length > 0) throw new Win32Exception((int)read);
            }
            catch (EntryPointNotFoundException) { }
        }
        if (mode.Length > 0) throw new IOException("Windows power-mode control is unavailable on this PC. Open Power & battery settings.");
        var status = PowerGetActiveScheme(0, out var guid);
        if (status != 0) throw new Win32Exception((int)status);
        try
        {
            var active = Marshal.PtrToStructure<Guid>(guid);
            var size = 0u;
            status = PowerReadFriendlyName(0, ref active, 0, 0, null, ref size);
            if (size is 0 or > 4096) return $"Active power plan: {active}.";
            var data = new byte[size];
            status = PowerReadFriendlyName(0, ref active, 0, 0, data, ref size);
            return $"Active power plan: {(status == 0 ? System.Text.Encoding.Unicode.GetString(data).TrimEnd('\0') : active.ToString())}.";
        }
        finally { LocalFree(guid); }
    }

    private static string Status()
    {
        string[] Read(string query, Func<dynamic, string?> format)
        {
            try { return Wmi(@"root\CIMV2", query, format); }
            catch (Exception error) when (error is COMException or IOException) { return ["Unavailable"]; }
        }
        var cpus = Read("SELECT Name FROM Win32_Processor", item => (string?)item.Name);
        var gpus = GraphicsAdapters();
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var ram = GlobalMemoryStatusEx(ref memory) ? $"{memory.AvailablePhysical / 1073741824d:F1} GiB free of {memory.TotalPhysical / 1073741824d:F1} GiB" : "Unavailable";
        var disks = DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady)
            .Select(drive => $"{drive.Name} {drive.AvailableFreeSpace / 1073741824d:F1} GiB free of {drive.TotalSize / 1073741824d:F1} GiB");
        return $"Battery: {BatteryStatus()}\nCPU: {string.Join(", ", cpus)}\nRAM: {ram}\nGPU: {(gpus.Count == 0 ? "Unavailable" : string.Join(", ", gpus))}\nStorage: {string.Join(", ", disks)}";
    }

    private static string BatteryStatus()
    {
        if (!GetSystemPowerStatus(out var power) || power.Flags == 255) return "Unavailable";
        if ((power.Flags & 128) != 0) return "No system battery";
        if (power.Percent == 255) return "Charge level unavailable";
        var source = power.Ac switch { 1 => "plugged in", 0 => "on battery", _ => "power source unknown" };
        return $"{power.Percent}% · {source}";
    }

    private static unsafe List<string> GraphicsAdapters()
    {
        const int adapterNotFound = unchecked((int)0x887A0002);
        const uint softwareAdapter = 2;
        var result = new List<string>();
        var iid = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
        if (CreateDXGIFactory1(ref iid, out var factory) < 0) return result;
        try
        {
            // Slot 12 is IDXGIFactory1::EnumAdapters1 after IUnknown, IDXGIObject, and IDXGIFactory.
            var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)factory)[12];
            for (var index = 0u; index < 64; index++)
            {
                nint adapter;
                var status = enumerate(factory, index, &adapter);
                if (status == adapterNotFound || status < 0) break;
                try
                {
                    // Slot 10 is IDXGIAdapter1::GetDesc1 after IDXGIAdapter::CheckInterfaceSupport.
                    var describe = (delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)(*(nint**)adapter)[10];
                    AdapterDescription description;
                    if (describe(adapter, &description) < 0 || (description.Flags & softwareAdapter) != 0) continue;
                    var name = new string(description.Name).Trim();
                    result.Add($"{name} ({description.DedicatedVideoMemory / 1073741824d:F2} GiB dedicated)");
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return result;
    }

    private static string[] Wmi(string scope, string query, Func<dynamic, string?> describe)
    {
        object? locator = null, service = null, rows = null;
        var result = new List<string>();
        try
        {
            locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!)!;
            service = ((dynamic)locator).ConnectServer(".", scope);
            rows = ((dynamic)service).ExecQuery(query);
            foreach (object row in (dynamic)rows)
            {
                try { if (describe(row) is { Length: > 0 } text) result.Add(text.Trim()); }
                finally { Release(row); }
            }
            if (result.Count == 0) throw new IOException("The requested information or control is unavailable on this PC.");
            return result.ToArray();
        }
        finally { Release(rows); Release(service); Release(locator); }
    }

    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

    private static string StartTimer(int minutes)
    {
        if (minutes is < 1 or > 1440) throw new IOException("Use a timer duration of 1–1,440 minutes.");
        Schedule(TimeSpan.FromMinutes(minutes), "Mercury timer", $"Your {minutes}-minute timer is finished.");
        return $"Started a {minutes}-minute timer. Keep this Mercury app running.";
    }

    private static string StartReminder(string text, int minute)
    {
        if (minute is < 0 or >= 1440 || text.Length is 0 or > 150) throw new ArgumentException("Use a 24-hour time and a short reminder.");
        var now = DateTime.Now;
        var due = now.Date.AddMinutes(minute);
        if (due <= now) due = due.AddDays(1);
        Schedule(due - now, "Mercury reminder", text);
        return $"Reminder set for {due:g}. Keep this Mercury app running.";
    }

    private static void Schedule(TimeSpan delay, string title, string message)
    {
        if (Timers.Count >= 16) throw new IOException("Up to 16 timers and reminders can run at once.");
        var timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Timers.Remove(timer);
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        };
        Timers.Add(timer);
        timer.Start();
    }

    [GeneratedRegex(@"^set (?:system )?(volume|brightness) to (\d{1,3})%?$", RegexOptions.CultureInvariant)]
    private static partial Regex LevelPattern();
    [GeneratedRegex(@"^set (.{1,100}) volume to (\d{1,3})%?$", RegexOptions.CultureInvariant)]
    private static partial Regex AppLevelPattern();
    [GeneratedRegex(@"^(?:start|set) (?:a )?timer (?:for )?(\d{1,4}) minutes?$", RegexOptions.CultureInvariant)]
    private static partial Regex TimerPattern();
    [GeneratedRegex(@"^remind me at (\d{1,2}:\d{2}) to (.{1,150})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReminderPattern();

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { internal byte Ac, Flags, Percent, Saver; internal uint Seconds, FullSeconds; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
    }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct AdapterDescription
    {
        internal fixed char Name[128];
        internal uint Vendor, Device, Subsystem, Revision;
        internal nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        internal long Luid;
        internal uint Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint handle);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(nint root, out nint guid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid guid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid guid);
    [DllImport("powrprof.dll")] private static extern uint PowerGetUserConfiguredACPowerMode(out Guid guid);
    [DllImport("powrprof.dll")] private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid guid);
    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid id, out nint factory);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(nint root, ref Guid guid, nint subgroup, nint setting, byte[]? buffer, ref uint size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeout(nint hwnd, uint message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}
