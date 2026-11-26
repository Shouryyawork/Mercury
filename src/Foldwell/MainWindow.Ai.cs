using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Foldwell.AI;
using Foldwell.Views;
using Microsoft.Win32;

namespace Foldwell;

public partial class MainWindow
{
    private readonly IntelligenceJobs aiJobs = new();
    private bool closeAfterAi;
    private TextBlock? aiSettingsStatus;
    private AiPreferences AiOptions => preferences.Ai ?? new();
    private bool ConceptSuggestionsEnabled => AiOptions.ConceptSuggestions;
    private Window AiDialogOwner => separateSettings ?? this;

    private void CancelConceptAnalysis() => aiJobs.Cancel(AiFeature.Concepts);

    private void CancelAiClick(object sender, RoutedEventArgs e) => aiJobs.Cancel();

    private async Task<T?> RunAiAsync<T>(AiFeature feature, object request, bool allowInstall = true, Action<string>? feedback = null) where T : class
    {
        if (feature == AiFeature.Concepts && !ConceptSuggestionsEnabled) return null;
        if (!CanRunAi()) return null;
        if (!AiModels.Installed(feature) && (!allowInstall || !await InstallModelAsync(feature, null)))
            return null;
        if (feature == AiFeature.Concepts && !ConceptSuggestionsEnabled || !CanRunAi()) return null;
        var mode = AiOptions.Mode;
        return await WithAiWorkerAsync(feature, feature == AiFeature.Speech ? "Starting offline transcription…" : "Finding concepts locally…",
            (progress, cancellation) => AiModels.RunAsync<T>(feature, request, mode, progress, cancellation), allowInstall, feedback);
    }

    private bool CanRunAi(Action<string>? feedback = null)
    {
        var reason = busy || closeAfterAi || aiJobs.IsBusy ? "Finish or cancel the current operation first."
            : null;
        if (reason is null) return true;
        Status(reason);
        feedback?.Invoke(reason);
        return false;
    }

    private async Task<T?> WithAiWorkerAsync<T>(AiFeature feature, string initial,
        Func<IProgress<string>, CancellationToken, Task<T>> operation, bool showError, Action<string>? feedback = null) where T : class
    {
        if (!CanRunAi(feedback) || aiJobs.TryStart(feature) is not { } job) return null;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
        using var stopAll = IntelligenceChannel.ObserveStopAll(work);
        var token = work.Token;
        AiCancelButton.Visibility = Visibility.Visible;
        void Report(string message, bool error = false)
        {
            ReportAi(message, error);
            feedback?.Invoke(message);
        }
        Report(initial);
        var progress = new Progress<string>(message =>
        {
            if (job.CanReport && !token.IsCancellationRequested) Report(message);
        });
        try
        {
            var result = await Task.Run(() => operation(progress, token), token);
            token.ThrowIfCancellationRequested();
            Report("Local AI finished.");
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Report("Local AI cancelled.");
            return null;
        }
        catch (Exception ex) when (IsExpected(ex) || ex is HttpRequestException or JsonException or OperationCanceledException or CryptographicException)
        {
            Report(ex.Message, error: true);
            if (showError && IsVisible)
                LocalDialog.Notice(AiDialogOwner, "Local AI", ex.Message);
            return null;
        }
        finally
        {
            job.Dispose();
            AiCancelButton.Visibility = Visibility.Collapsed;
            if (closeAfterAi) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ReportAi(string message, bool error = false)
    {
        Status(message, error);
        if (aiSettingsStatus is not null) aiSettingsStatus.Text = message;
    }

    private async Task<bool> InstallModelAsync(AiFeature feature, string? local)
    {
        if (!CanRunAi()) return false;
        var spec = AiModels.Spec(feature);
        if (local is null && !LocalDialog.Confirm(AiDialogOwner, "Download local model",
                $"Download {spec.Title} ({AiModels.SizeLabel(spec.DownloadBytes)})? The model uses {AiModels.SizeLabel(spec.InstalledBytes)} on disk and runs offline after installation.",
                "Download"))
            return false;
        var needsRuntime = VisualCppRuntime.RequiredFor(feature);
        if (needsRuntime && !LocalDialog.Confirm(AiDialogOwner, "Install Microsoft runtime",
                "Granite needs the Microsoft Visual C++ x64 runtime on this PC. Download and run Microsoft's signed setup now?",
                "Install"))
            return false;
        var mode = AiOptions.Mode;
        var installed = await WithAiWorkerAsync(feature, $"Preparing {spec.Title}…", async (progress, token) =>
        {
            if (needsRuntime) await VisualCppRuntime.InstallAsync(progress, token);
            await AiModels.InstallAsync(feature, local, mode, progress, token);
            return spec;
        }, true);
        if (installed is null) return false;
        ReportAi($"{spec.Title} is ready for offline use.");
        return true;
    }

    private string? ChooseModelImport()
    {
        var folder = new OpenFolderDialog { Title = "Choose the folder containing the Granite ONNX files and tokenizer.json" };
        return folder.ShowDialog(AiDialogOwner) == true ? folder.FolderName : null;
    }

    private void LocalAiSettings(StackPanel body)
    {
        var options = AssistantPreferences.Read();
        body.Children.Add(CoreHeading("Conversational intelligence"));
        var fast = SettingHint("Qwen Fast · Everyday answers, workspace search, documents and images");
        var thinking = SettingHint("Qwen Thinking · Extended reasoning with the same workspace tools and context");
        body.Children.Add(fast);
        body.Children.Add(thinking);
        body.Children.Add(SettingHint("Both profiles share one physical Qwen model and the same conversations in Search and Desktop."));
        SettingRow(body, "Default profile", "Applies when opening a new assistant window.",
            SettingChoice("Default profile", ["Qwen Fast", "Qwen Thinking"], $"Qwen {options.DefaultProfile}",
                value => SaveOptions(options with { DefaultProfile = value.EndsWith("Thinking", StringComparison.Ordinal) ? QwenProfile.Thinking : QwenProfile.Fast })));
        string[] residency = ["Release after reply", "30 seconds", "90 seconds", "3 minutes", "10 minutes"];
        int[] seconds = [0, 30, 90, 180, 600];
        var selected = Array.IndexOf(seconds, options.ResidencySeconds);
        SettingRow(body, "Keep Qwen loaded", "Search and Desktop reuse a warm model between replies.",
            SettingChoice("Qwen residency", residency, residency[selected < 0 ? 2 : selected],
                value => SaveOptions(options with { ResidencySeconds = seconds[Array.IndexOf(residency, value)] })));

        var details = SettingHint("Checking the local runtime…");
        body.Children.Add(details);
        var actions = new WrapPanel { Margin = new Thickness(0, 9, 0, 6) };
        body.Children.Add(actions);
        var reconnect = new Button { Content = "Reconnect Ollama", Margin = new Thickness(0, 0, 7, 5) };
        var release = new Button { Content = "Release AI memory", Margin = new Thickness(0, 0, 7, 5) };
        var stop = new Button { Content = "Stop all AI activity", Margin = new Thickness(0, 0, 7, 5) };
        var actionStatus = SettingHint("");
        body.Children.Add(actionStatus);
        foreach (var button in new[] { reconnect, release, stop }) actions.Children.Add(button);
        reconnect.Click += async (_, _) => await RuntimeAction(IntelligenceOperation.Reconnect);
        release.Click += async (_, _) => await RuntimeAction(IntelligenceOperation.ReleaseModel);
        stop.Click += async (_, _) => await RuntimeAction(IntelligenceOperation.StopAll);
        _ = RuntimeAction(IntelligenceOperation.RuntimeStatus);

        body.Children.Add(CoreHeading("Transcription intelligence"));
        AddModelSettings(body, AiFeature.Speech);
        body.Children.Add(CoreHeading("Supporting intelligence"));
        body.Children.Add(SettingHint("Granite suggests concepts and relationships. Optional Qwen embeddings improve semantic retrieval in the personal knowledge index."));
        SettingRow(body, "Concept processing", "Quiet uses fewer CPU threads for concept matching.",
            SettingChoice("Processing mode", ["Quiet", "Fast"], AiOptions.Fast ? "Fast" : "Quiet",
                value => Remember(preferences with { Ai = AiOptions with { Fast = value == "Fast" } })));
        SettingToggle(body, "Concept suggestions and highlights", "Analyze on request.",
            ConceptSuggestionsEnabled, value =>
            {
                Remember(preferences with { Ai = AiOptions with { ConceptSuggestions = value } });
                if (!value) CancelConceptAnalysis();
                RefreshConceptHighlights();
            });
        AddModelSettings(body, AiFeature.Concepts);
        aiSettingsStatus = SettingHint("");
        body.Children.Add(aiSettingsStatus);

        void SaveOptions(AssistantPreferences next) => Run(() => { next.Save(); options = next; }, "Mercury Core preferences");

        async Task RuntimeAction(IntelligenceOperation operation)
        {
            var button = operation switch
            {
                IntelligenceOperation.Reconnect => reconnect, IntelligenceOperation.ReleaseModel => release,
                IntelligenceOperation.StopAll => stop, _ => null
            };
            if (button is not null) button.IsEnabled = false;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(operation == IntelligenceOperation.Reconnect ? 45 : 20));
                if (operation == IntelligenceOperation.StopAll)
                {
                    aiJobs.Cancel();
                    await IntelligenceChannel.StopAllAsync(timeout.Token);
                    actionStatus.Text = "Stopped Mercury AI activity.";
                    return;
                }
                if (operation == IntelligenceOperation.ReleaseModel)
                {
                    await IntelligenceChannel.SendAsync(new(operation), timeout.Token);
                    actionStatus.Text = "Qwen memory released.";
                    operation = IntelligenceOperation.RuntimeStatus;
                }
                var result = await IntelligenceChannel.SendAsync(new(operation), timeout.Token);
                if (result.Runtime is not { } runtime) return;
                var device = !runtime.Loaded ? "Not loaded" : runtime.GpuBytes == 0 ? "CPU" :
                    runtime.GpuBytes >= runtime.ResidentBytes ? "GPU" : "GPU and system memory";
                details.Text = runtime.Installed
                    ? $"{runtime.Model} · {runtime.Parameters ?? "Unknown size"} parameters · {runtime.Quantization ?? "Unknown quantization"}\n" +
                        $"{AiModels.SizeLabel(runtime.InstalledBytes)} installed · Ollama {runtime.RuntimeVersion} · {device}"
                    : $"Ollama {runtime.RuntimeVersion} connected. Install {runtime.Model} to enable Qwen.";
                fast.Text = runtime.Installed ? "Qwen Fast · Available · extended reasoning off" : "Qwen Fast · Model unavailable";
                thinking.Text = runtime.Installed && runtime.ThinkingSupported ? "Qwen Thinking · Available · extended reasoning on" :
                    "Qwen Thinking · Requires a thinking-capable Qwen runtime";
                if (operation == IntelligenceOperation.Reconnect) actionStatus.Text = "Connected to local Ollama.";
            }
            catch (Exception error) when (IsExpected(error) || error is HttpRequestException or OperationCanceledException)
            {
                if (operation is IntelligenceOperation.RuntimeStatus or IntelligenceOperation.Reconnect)
                    details.Text = "Local Ollama is disconnected. Reconnect to check Qwen availability.";
                if (button is not null) actionStatus.Text = error is OperationCanceledException ? "Mercury Core did not respond in time." : error.Message;
            }
            finally { if (button is not null) button.IsEnabled = true; }
        }
    }

    private static TextBlock CoreHeading(string label)
    {
        var heading = new TextBlock { Text = label, FontSize = 17, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 19, 0, 5) };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        return heading;
    }

    private void AddModelSettings(StackPanel body, AiFeature feature)
    {
        var spec = AiModels.Spec(feature);
        var controls = new StackPanel();
        var actions = new WrapPanel { MaxWidth = 246 };
        var state = SettingHint("");
        controls.Children.Add(state);
        controls.Children.Add(actions);
        var install = new Button { Margin = new Thickness(0, 3, 5, 3) };
        var remove = new Button { Content = "Remove", Margin = new Thickness(0, 3, 5, 3) };
        void Update()
        {
            var installed = AiModels.Installed(feature);
            state.Text = installed ? $"Installed · {AiModels.SizeLabel(spec.InstalledBytes)}" : $"Download · {AiModels.SizeLabel(spec.DownloadBytes)}";
            install.Content = installed ? "Repair" : "Install";
            AutomationProperties.SetName(install, $"{install.Content} {spec.Title}");
            remove.IsEnabled = Directory.Exists(AiModels.ModelDirectory(feature));
        }
        install.Click += async (_, _) => { await InstallModelAsync(feature, null); Update(); };
        var import = new Button { Content = "Import", Margin = new Thickness(0, 3, 5, 3) };
        AutomationProperties.SetName(import, $"Import {spec.Title}");
        import.Click += async (_, _) =>
        {
            if (!CanRunAi() || ChooseModelImport() is not { } path) return;
            await InstallModelAsync(feature, path);
            Update();
        };
        remove.Click += (_, _) => Run(() =>
        {
            if (aiJobs.IsBusy) { Status("Cancel the active AI job before removing a model."); return; }
            if (!LocalDialog.Confirm(AiDialogOwner, "Remove local model", $"Remove {spec.Title} from this PC?", "Remove")) return;
            AiModels.Remove(feature);
            ReportAi($"{spec.Title} removed.");
            Update();
        }, "Remove local model");
        actions.Children.Add(install);
        if (feature != AiFeature.Speech) actions.Children.Add(import);
        actions.Children.Add(remove);
        controls.Children.Add(SettingButton("Model and license", () => Run(() => ShellOpen(spec.License), "Open model card"), "Ghost"));
        Update();
        SettingRow(body, spec.Title, feature == AiFeature.Speech
            ? "On-demand offline transcription with playback timestamps. Loads for each transcription and releases when the worker exits."
            : "Semantic matching for concepts", controls);
    }
}
