using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Foldwell.Search;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void MercuryGlassChecks(string temp, string shots)
    {
        var app = CreateTestApplication();
        using var workspace = new Workspace(Path.Combine(temp, "glass"));
        var project = workspace.SaveProject(new(Guid.NewGuid(), "Studio launch", "Plans and reference notes for the product studio.", "sage", false));
        workspace.CreateNote("Development roadmap", "Write the first three release milestones.", project.Id, null);
        workspace.CreateNote("Field research", "Interview notes and open questions.", null, null);
        workspace.CreateNote("Ideas for the workshop", "A list of sketches to revisit.", null, null);
        var backdrop = new Window
        {
            Title = "Mercury glass test background", WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = 0, Top = 0, Width = SystemParameters.PrimaryScreenWidth, Height = SystemParameters.PrimaryScreenHeight,
            Background = new LinearGradientBrush(Color.FromRgb(176, 198, 205), Color.FromRgb(212, 193, 170), 18),
            ResizeMode = ResizeMode.NoResize, Topmost = true
        };
        var dark = new MainWindow(workspace, new Preferences(Ui: new InterfacePreferences(Scheme: "Dark", ReducedMotion: true)), isolated: true)
        { ShowInTaskbar = false, Left = 75, Top = 75, Width = 1080, Height = 680 };
        var oldShots = Environment.GetEnvironmentVariable("TITANIUM_QA_SHOTS");
        Environment.SetEnvironmentVariable("TITANIUM_QA_SHOTS", shots);
        try
        {
            backdrop.Show();
            dark.Show();
            dark.Topmost = true;
            Pump(550);
            var hwnd = new WindowInteropHelper(dark).Handle;
            var background = new WindowInteropHelper(backdrop).Handle;
            SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x13);
            var bright = CheckGlassGap(dark, background);
            OverlayShot(hwnd, "desktop-dark-bright-behind");
            backdrop.Background = new LinearGradientBrush(Color.FromRgb(31, 39, 48), Color.FromRgb(62, 46, 52), 18);
            Pump(550);
            SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x13);
            var shaded = CheckGlassGap(dark, background);
            OverlayShot(hwnd, "desktop-dark-dark-behind");
            Check(bright != shaded, "The visible gap follows the actual window beneath Mercury");
            dark.Width = 390;
            dark.Height = 650;
            Pump(300);
            Get<ScrollViewer>(dark, "CardScroll").ScrollToTop();
            Pump(100);
            OverlayShot(hwnd, "desktop-dark-390");
            dark.Width = 820;
            Pump(300);
            CheckGlassGap(dark, background);
            OverlayShot(hwnd, "desktop-dark-820");
            SystemCommands.MaximizeWindow(dark);
            Pump(300);
            Check(dark.WindowState == WindowState.Maximized, "Mercury glass window maximizes");
            SystemCommands.RestoreWindow(dark);
            Pump(300);
            dark.Hide();

            using var lightWorkspace = new Workspace(Path.Combine(temp, "glass-light"));
            lightWorkspace.CreateNote("Workshop plan", "Open questions and checkpoints for the design workshop.", null, null);
            var light = new MainWindow(lightWorkspace, new Preferences(Ui: new InterfacePreferences(Scheme: "Light", ReducedMotion: true)), isolated: true)
            { ShowInTaskbar = false, Left = 54, Top = 62, Width = Math.Min(1440, SystemParameters.WorkArea.Width - 95), Height = 680, Topmost = true };
            try
            {
                light.Show();
                Pump(550);
                CheckGlassGap(light, background);
                OverlayShot(new WindowInteropHelper(light).Handle, "desktop-light-wide");
            }
            finally { light.Close(); }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_QA_SHOTS", oldShots);
            dark.Close();
            backdrop.Close();
            app.Shutdown();
        }
    }

    private static uint CheckGlassGap(MainWindow window, nint background)
    {
        var left = Get<FrameworkElement>(window, "FilesPane");
        var main = Get<FrameworkElement>(window, "MainPane");
        var rightOfSidebar = left.PointToScreen(new Point(left.ActualWidth, 0)).X;
        var origin = main.PointToScreen(new Point(0, 60));
        var point = new CursorPoint
        {
            X = (int)((rightOfSidebar + origin.X) / 2), Y = (int)origin.Y
        };
        var input = WindowFromPoint(point);
        GetWindowThreadProcessId(input, out var inputProcess);
        Check(origin.X - rightOfSidebar >= 3 && inputProcess == Environment.ProcessId &&
            input != background && input != new WindowInteropHelper(window).Handle,
            "Transparent gaps intercept input before it can reach the application underneath");
        var desktop = GetDC(0);
        var target = CreateCompatibleDC(desktop);
        var bitmap = CreateCompatibleBitmap(desktop, 1, 1);
        var previous = SelectObject(target, bitmap);
        try
        {
            if (!BitBlt(target, 0, 0, 1, 1, desktop, point.X, point.Y, 0x40CC0020))
                throw new IOException("Desktop pixel capture failed.");
            var rgb = GetPixel(target, 0, 0);
            var underlying = GetPixel(desktop, point.X - 30, point.Y - 80);
            Console.WriteLine($"GAP at {point.X},{point.Y}: {rgb:X6}; nearby {underlying:X6}, handle {input}");
            return rgb;
        }
        finally { SelectObject(target, previous); DeleteObject(bitmap); DeleteDC(target); ReleaseDC(0, desktop); }
    }

    private static void MercuryRecordingChecks(string temp, string audio, string worker, string shots)
    {
        var app = CreateTestApplication();
        Directory.CreateDirectory(shots);
        var workerFolder = Path.Combine(AppContext.BaseDirectory, "Workers", "Foldwell.Speech");
        Directory.CreateDirectory(workerFolder);
        foreach (var name in new[] { "Foldwell.Speech.exe", "onnxruntime.dll", "sherpa-onnx-c-api.dll" })
            File.Copy(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(worker))!, name), Path.Combine(workerFolder, name), true);
        using var workspace = new Workspace(Path.Combine(temp, "recordings"));
        var project = workspace.SaveProject(new(Guid.NewGuid(), "Workshop", "Recording fixtures.", "sage", false));
        var window = new MainWindow(workspace, new Preferences(Ui: new InterfacePreferences(Scheme: "Dark", ReducedMotion: true)), isolated: true)
        { ShowInTaskbar = false, Width = 1000, Height = 730 };
        var synchronization = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            window.Show();
            Pump();
            Click(Get<Button>(window, "ArchiveAudioNav"));
            Pump();
            Check(Get<Button>(window, "NewRecordingButton").IsVisible && Get<Button>(window, "ImportRecordingButton").IsVisible,
                "Recordings offers New recording and Import audio");
            if (Audio.CaptureSession.Microphones().Length > 1)
            {
                Click(Get<Button>(window, "NewRecordingButton"));
                Pump(700);
                Check(Get<Border>(window, "CaptureDock").IsVisible, "The real microphone starts only through New recording");
                Click(Get<Button>(window, "PauseCaptureButton"));
                var paused = Get<TextBlock>(window, "CaptureClock").Text;
                Pump(500);
                Check(paused.StartsWith("Paused", StringComparison.Ordinal) &&
                    Get<TextBlock>(window, "CaptureClock").Text == paused, "Pause stops recording time and leaves Resume available");
                Click(Get<Button>(window, "PauseCaptureButton"));
                Pump(700);
                Click(Get<Button>(window, "StopCaptureButton"));
                WaitFor(() => { Pump(); return !Get<Border>(window, "CaptureDock").IsVisible; }, "Microphone capture stops and saves");
                Check(workspace.Recordings.Values.Single().Duration.TotalSeconds > .3,
                    "Resumed microphone audio saves in the original recording format");
            }
            else Console.WriteLine("SKIP No Windows microphone endpoint is available.");
            var import = window.ImportRecordingAsync(Path.GetFullPath(audio));
            WaitFor(() => { Pump(); return import.IsCompleted; }, "Audio import completes");
            var entry = import.GetAwaiter().GetResult() ?? throw new IOException("No imported recording.");
            Check(entry.SampleRate == Audio.PcmWave.SampleRate && entry.Duration.TotalSeconds > 1, "Imported speech is normalized to legacy WAV storage");
            workspace.SaveRecording(entry with { ProjectId = project.Id });
            Check(workspace.Recordings[entry.Id].ProjectId == project.Id, "The recording can be associated with a project");
            var transcribe = Get<Button>(window, "TranscribeButton");
            var cancel = Get<Button>(window, "CancelTranscriptionButton");
            Click(transcribe);
            Check(cancel.IsVisible, "The normal recording view shows a cancellation control");
            Click(cancel);
            WaitFor(() => { Pump(); return !cancel.IsVisible; }, "Cancellation leaves the recording available");
            Check(workspace.ReadTranscript(entry.Id) is null, "Cancelled transcription does not write a transcript");
            var timing = Stopwatch.StartNew();
            Click(transcribe);
            WaitFor(() => { Pump(); return !cancel.IsVisible; }, "Offline Parakeet finishes", 120_000);
            var transcript = workspace.ReadTranscript(entry.Id) ?? throw new IOException("Parakeet did not save a transcript.");
            var text = transcript.Text;
            var segments = transcript.Segments;
            Console.WriteLine($"PARAKEET {timing.Elapsed.TotalSeconds:F2}s on {entry.Duration.TotalSeconds:F2}s audio, {segments.Length} passages");
            Check(text.Contains("report", StringComparison.OrdinalIgnoreCase) && text.Contains("Thursday", StringComparison.OrdinalIgnoreCase) &&
                segments.Length > 0 && segments.All(s => s.StartSeconds >= 0 && s.EndSeconds <= entry.Duration.TotalSeconds + .1),
                "Live local transcription retains test speech and valid playback timestamps");
            var box = Get<TextBox>(window, "TranscriptBox");
            Check(box.Text == text && Get<Expander>(window, "TranscriptPassages").IsVisible, "Saved Parakeet text and timestamp navigation open in Desktop");
            Click(Get<Button>(window, "LoadRecordingButton"));
            Pump(600);
            Check(Get<PlaybackWaveform>(window, "PositionSlider").Value > .1,
                "The Windows playback position advances for the saved recording");
            Click(Get<Button>(window, "PlayPauseButton"));
            Shot(window, shots, "recording-and-transcript", 1000, 730);
            box.Text += "\nReviewed.";
            Pump(800);
            Check(workspace.ReadTranscript(entry.Id)?.Text.EndsWith("Reviewed.", StringComparison.Ordinal) == true,
                "Reading and editing preserve the original recording and save transcript edits");
            OpenHeaderMenuItem(window, "TranscriptActionsButton", "Save as a new note");
            Check(workspace.Notes.Values.Single().Info.ProjectId == project.Id,
                "Converting the transcript creates a linked note in the recording’s project");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(synchronization);
            window.Close();
            app.Shutdown();
        }
    }
}
