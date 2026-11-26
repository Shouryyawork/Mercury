extern alias TitaniumSearch;

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Foldwell.Search;
using Foldwell.Storage;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Titanium.Intelligence;
using SystemOperation = TitaniumSearch::Foldwell.Views.SystemOperation;
using WindowsSystem = TitaniumSearch::Foldwell.Views.WindowsSystem;
using ScreenTarget = TitaniumSearch::Foldwell.Views.ScreenTarget;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static async Task Phase2Fixtures()
    {
        Check(WindowsSettingsCatalog.Pages.Length > 190 && WindowsSettingsCatalog.Pages.Select(page => page.Page).Distinct().Count() ==
            WindowsSettingsCatalog.Pages.Length, "Windows Settings catalog has unique page IDs");
        Check(WindowsSettingsCatalog.Contains("privacy-microphone") && WindowsSettingsCatalog.Contains("apps-volume") &&
            WindowsSettingsCatalog.Contains("personalization-textinput-copilot-hardwarekey"), "Windows Settings catalog covers microphone, mixer and Copilot");
        Check(Tools.Parse("set system volume to 44%")?.Action is WindowsControl && Tools.Parse("set volume to 101") is null &&
            Tools.Parse("open settings ../../file") is null, "Deterministic Search commands validate ranges and Settings page IDs");
        Check(WindowsSystem.Parse("Remind me at 8:05 to Read the draft") is { Operation: SystemOperation.Reminder, Value: 485, Target: "Read the draft" },
            "Reminder parsing preserves the user’s text and accepts a 24-hour time");
        var hardware = await WindowsSystem.ExecuteAsync(new(SystemOperation.Status));
        Console.WriteLine(hardware);
        Check(hardware.Contains("CPU:") && hardware.Contains("GiB"), "Native CPU, RAM, storage and battery status reads");
        Check(hardware.Contains("GPU:") && !hardware.Contains("GPU: Unavailable"), "Native DXGI reports installed graphics adapters");
        var power = await WindowsSystem.ExecuteAsync(new(SystemOperation.Power));
        Console.WriteLine(power);
        Check(power.Contains("Configured power mode:") || power.Contains("Active power plan:"), "Native Windows power configuration is readable");
        var volume = await WindowsSystem.ExecuteAsync(new(SystemOperation.Volume));
        Console.WriteLine(volume);
        Check(volume.Contains('%'), "Native default render endpoint exposes volume");
        try
        {
            var brightness = await WindowsSystem.ExecuteAsync(new(SystemOperation.Brightness));
            Console.WriteLine(brightness);
            var level = System.Text.RegularExpressions.Regex.Match(brightness, @"(?<level>\d+)%");
            if (level.Success && brightness.Count(c => c == '%') == 1)
            {
                var requested = int.Parse(level.Groups["level"].Value, System.Globalization.CultureInfo.InvariantCulture);
                var written = await WindowsSystem.ExecuteAsync(new(SystemOperation.Brightness, Value: requested));
                Check(written == brightness, "The internal panel accepts its current brightness through the native setter");
            }
        }
        catch (Exception error) when (error is IOException or System.Runtime.InteropServices.COMException) { Console.WriteLine($"LIMIT Brightness: {error.Message}"); }

        using var mail = JsonDocument.Parse("""
            {"id":"m1","threadId":"t1","snippet":"Fallback","payload":{"headers":[{"name":"Subject","value":"Supply delivery"}],
            "parts":[{"mimeType":"text/plain","body":{"data":"RHVlIE1vbmRheQ"}},{"mimeType":"text/html","body":{"data":"PGI-Qm9keTwvYj4"}},
            {"mimeType":"application/pdf","filename":"packing-list.pdf","body":{"attachmentId":"a1","size":914}}]}}
            """);
        var message = GmailReadOnly.ParseMessage(mail.RootElement);
        Check(message.Subject == "Supply delivery" && message.Body == "Due Monday" &&
            message.Attachments.Single() is { Id: "a1", MessageId: "m1", Size: 914 },
            "Gmail MIME fixture prefers plain text and attributes attachment to the source message");
        using var html = JsonDocument.Parse("""
            {"id":"m2","threadId":"t1","payload":{"mimeType":"text/html","body":{"data":"PGI-Qm9keTwvYj4"}}}
            """);
        Check(GmailReadOnly.ParseMessage(html.RootElement).Body.Trim() == "Body", "HTML-only Gmail fixture extracts readable text without rendering markup");

        var source = PdfSource.Read("""
            {"body":{"children":[{"$ref":"#/texts/0"},{"$ref":"#/tables/0"},{"$ref":"#/pictures/0"}]},
            "pages":{"1":{},"2":{},"3":{}},"texts":[{"self_ref":"#/texts/0","text":"Signed by Mira.","prov":[{"page_no":1}]},
            {"self_ref":"#/texts/1","text":"Revenue by year."}],"tables":[{"self_ref":"#/tables/0","label":"table",
            "prov":[{"page_no":3}],"data":{"table_cells":[{"text":"2026","start_row_offset_idx":0,"start_col_offset_idx":0},
            {"text":"USD 100","start_row_offset_idx":0,"start_col_offset_idx":1}]}}],
            "pictures":[{"self_ref":"#/pictures/0","label":"picture","prov":[{"page_no":3}],"captions":[{"$ref":"#/texts/1"}]}]}
            """, false, 9999);
        Check(source.Length == 3 && source[1] is { Page: 2 } && source[2] is { Page: 3 } &&
            source[2].Text.Contains("2026 | USD 100") && source[2].Text.Contains("Revenue by year."),
            "PDF extraction preserves blank-page numbering, table cells and figure captions");
    }

    private static async Task Phase2PdfAsync(string digital, string scanned)
    {
        var watch = Stopwatch.StartNew();
        var pages = await DocumentInput.ReadAsync(digital, CancellationToken.None);
        Check(pages.Length == 3 && pages[0] is { Page: 1 } && pages[2] is { Page: 3 } &&
            pages[0].Text.Contains("Cedar") && pages[2].Text.Contains("The deadline"), "Real Docling extracts correct PDF page numbers across a blank page");
        Console.WriteLine($"DIGITAL PDF elapsed={watch.Elapsed.TotalMilliseconds:F0}ms");
        watch.Restart();
        var scan = await DocumentInput.ReadAsync(scanned, CancellationToken.None);
        Check(scan.Length == 1 && scan[0].Page == 1 && scan[0].Text.Contains("BRAVO 317", StringComparison.OrdinalIgnoreCase),
            "Real OCR reads the invoice identifier from an image-only PDF and preserves its page");
        Console.WriteLine($"SCANNED PDF elapsed={watch.Elapsed.TotalMilliseconds:F0}ms");
    }

    private static void Phase2Screen(string temp, string output)
    {
        Directory.CreateDirectory(output);
        var processPath = Environment.ProcessPath ?? throw new IOException("The test app path is unavailable.");
        using var targetProcess = Process.Start(new ProcessStartInfo(processPath, "--phase2-screen-target") { UseShellExecute = false })
            ?? throw new IOException("Could not start the screen fixture.");
        GetCursorPos(out var original);
        try
        {
            WaitFor(() => { targetProcess.Refresh(); return targetProcess.MainWindowHandle != 0; }, "screen fixture");
            var handle = targetProcess.MainWindowHandle;
            if (!SetForegroundWindow(handle))
            {
                var thread = GetCurrentThreadId();
                var foreground = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                if (foreground != 0 && foreground != thread && AttachThreadInput(thread, foreground, true))
                {
                    try { SetForegroundWindow(handle); }
                    finally { AttachThreadInput(thread, foreground, false); }
                }
                if (GetForegroundWindow() != handle && GetWindowRect(handle, out var windowBounds))
                {
                    var point = new CursorPoint { X = windowBounds.Left + 25, Y = windowBounds.Top + 62 };
                    if (WindowFromPoint(point) == handle)
                    {
                        SetCursorPos(point.X, point.Y);
                        mouse_event(2, 0, 0, 0, 0);
                        mouse_event(4, 0, 0, 0, 0);
                    }
                }
            }
            WaitFor(() => GetForegroundWindow() == handle, "fixture foreground");
            var window = AutomationElement.FromHandle(handle);
            var button = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "fixture-button"));
            var bounds = button.Current.BoundingRectangle;
            SetCursorPos((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
            var watch = Stopwatch.StartNew();
            var target = ScreenTarget.Inspect();
            Check(target.Title == "Titanium screen QA fixture" && target.Control.Contains("Confirm receipt") && target.CanInvoke &&
                target.Bounds.Contains(target.Cursor), "Live UI Automation binds the pointer to an invokable foreground button");
            Check(target.SelectedText == "Synthetic screen selection", "Live UI Automation reads explicitly selected text from the foreground window");
            Console.WriteLine($"SCREEN UIA inspection={watch.Elapsed.TotalMilliseconds:F1}ms");
            watch.Restart();
            var image = Path.Combine(temp, "captured-region.png");
            target.Capture(image, region: true);
            Check(new FileInfo(image).Length > 50, "Explicit region capture returns a PNG");
            Console.WriteLine($"SCREEN region capture={watch.Elapsed.TotalMilliseconds:F1}ms");
            File.Copy(image, Path.Combine(output, "screen-region.png"), overwrite: true);
            target.Invoke();
            WaitFor(() => { targetProcess.Refresh(); return targetProcess.MainWindowTitle.Contains("invoked"); }, "one fixture button invocation");
            Check(targetProcess.MainWindowTitle == "Titanium screen QA fixture — invoked", "Explicit UI Automation action invokes the intended fixture button");
        }
        finally
        {
            SetCursorPos(original.X, original.Y);
            if (!targetProcess.HasExited)
            {
                if (!targetProcess.CloseMainWindow() || !targetProcess.WaitForExit(3000)) targetProcess.Kill();
            }
        }
    }

    private static void ShowScreenTarget()
    {
        var app = new System.Windows.Application();
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Screen guidance test fixture", FontSize = 20, Margin = new Thickness(0, 0, 0, 12) });
        var button = new Button { Content = "Confirm receipt", MinHeight = 38, Width = 150, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(button, "fixture-button");
        panel.Children.Add(button);
        var selection = new TextBox { Text = "Synthetic screen selection", Margin = new Thickness(0, 8, 0, 0) };
        panel.Children.Add(selection);
        var target = new Window { Title = "Titanium screen QA fixture", Width = 355, Height = 210,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Content = panel, Topmost = true };
        target.Loaded += (_, _) => { selection.Focus(); selection.SelectAll(); };
        button.Click += (_, _) => target.Title = "Titanium screen QA fixture — invoked";
        app.Run(target);
    }

    private static void Phase2BusySearch(string temp, string driver)
    {
        var originalWorkers = Process.GetProcessesByName("llama-server").Select(process =>
        {
            using (process) return process.Id;
        }).ToHashSet();
        using var broker = Process.Start(new ProcessStartInfo(driver, IntelligenceChannel.BrokerArgument)
            { UseShellExecute = false, CreateNoWindow = true }) ?? throw new IOException("Could not start the isolated broker.");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var document = Path.Combine(temp, "busy-analysis.txt");
            File.WriteAllText(document, string.Join("\n\n", Enumerable.Range(1, 95).Select(index =>
                $"Synthetic report section {index}. The Cedar group logged the cabin temperature each morning before the Harbor team " +
                "moved the instruments. Review the calibration, identify missing measurements and record the observed values in the worksheet.")));
            var analysis = IntelligenceChannel.SendAsync(new(IntelligenceOperation.AnalyzeDocument, Quiet: false, Attachment: document),
                cancel.Token, startIfMissing: false);
            WaitFor(() => ActiveWorkers().Length > 0, "live document model worker", 30_000);
            var workers = ActiveWorkers();
            Check(!analysis.IsCompleted, "Real local document analysis is active before Search is exercised");
            SearchActivationOnly(temp, driver);
            Check(!analysis.IsCompleted, "Real document analysis stayed in flight throughout Search activations");
            cancel.Cancel();
            try { analysis.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            WaitFor(() => ActiveWorkers().Length == 0, "inference worker release after document cancellation", 10_000);
            Check(workers.Length == 1, "Broker used one major GPU worker and released it after cancellation");
        }
        finally
        {
            if (!broker.HasExited) { broker.Kill(entireProcessTree: true); broker.WaitForExit(); }
        }

        int[] ActiveWorkers() => Process.GetProcessesByName("llama-server").Select(process =>
        {
            using (process) return process.Id;
        }).Where(pid => !originalWorkers.Contains(pid)).ToArray();
    }

}
