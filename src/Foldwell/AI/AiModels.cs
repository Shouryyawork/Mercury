using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Foldwell.Storage;

namespace Foldwell.AI;

internal sealed record AiPreferences(bool ConceptSuggestions = false, bool Fast = false)
{
    public string Mode => Fast ? "fast" : "quiet";
}

internal sealed record ModelAsset(string Name, long Bytes, string Sha256, string? Url = null);
internal sealed record ModelSpec(string Title, string Folder, string Worker, string License, ModelAsset[] Files, ModelAsset? Archive = null)
{
    public long DownloadBytes => Archive?.Bytes ?? Files.Sum(file => file.Bytes);
    public long InstalledBytes => Files.Sum(file => file.Bytes);
}

internal static class AiModels
{
    private const string SpeechArchiveFolder = "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming";
    private const string GraniteBase = "https://huggingface.co/onnx-community/granite-embedding-small-english-r2-ONNX/resolve/1dc7835ba0cb9c76a3618d0bf0c427c97671b3c8/onnx/";
    internal static string Root => Path.Combine(App.AiFolder, "Models");
    private static string Jobs => Path.Combine(App.AiFolder, "AI jobs");

    private static readonly ModelSpec Speech = new("Parakeet Unified English 0.6B INT8", "parakeet-unified-en-0.6b-int8",
        "Foldwell.Speech", "https://huggingface.co/nvidia/parakeet-unified-en-0.6b",
        [
            new("encoder.int8.onnx", 654040552, "6716910B7A0833997FEC7A410494C995D70124001A0E9B66D6370D6ACED577E0"),
            new("decoder.int8.onnx", 7257753, "A5E223392C90E75F8144CDB5EB95AF7625DB389E39EDEF2BD1A9C872B3298FE6"),
            new("joiner.int8.onnx", 1735860, "869F43F7D24595C55581AD3BF249A935FB8A71389FBDAA7504B9F46F93140F8A"),
            new("tokens.txt", 8952, "DC0B4584AB2E4DDBF888425C076C61B736E7356A015250DB7D307E6F1A8188FF")
        ],
        new(SpeechArchiveFolder + ".tar.bz2", 501350460, "99f63605b3a85a54c250c0869670a687b7d6598a47bf2421515e1f839a76e150",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" + SpeechArchiveFolder + ".tar.bz2"));

    private static readonly ModelSpec Granite = new("Granite Embedding Small English R2", "granite-embedding-small-english-r2",
        "Foldwell.Concepts", "https://huggingface.co/ibm-granite/granite-embedding-small-english-r2",
        [
            new("model_quantized.onnx", 598902, "A3FAD524AFC3F060216A8DDBB1AC89C9B6498FBA8995B5718BDE879076A2E9BA",
                GraniteBase + "model_quantized.onnx"),
            new("model_quantized.onnx_data", 51885568, "1F4CF47E4ADEC7F7AE09DB03D071BA8667E07F9A4203142C7EFA8D37FE453597",
                GraniteBase + "model_quantized.onnx_data"),
            new("tokenizer.json", 3583228, "6C8AAA9A542084F2457EAB775D4EEB51F92A70C0FD9DE28D5EDB0DDEC3C08D30",
                "https://huggingface.co/ibm-granite/granite-embedding-small-english-r2/resolve/2ab6fa8ea2d674564defd37171ae19079b864b33/tokenizer.json")
        ]);

    internal static ModelSpec Spec(AiFeature feature) => feature switch
    {
        AiFeature.Speech => Speech,
        AiFeature.Concepts => Granite,
        _ => throw new ArgumentOutOfRangeException(nameof(feature))
    };
    internal static string ModelDirectory(AiFeature feature) => Path.Combine(Root, Spec(feature).Folder);
    internal static string SizeLabel(long bytes) => $"{bytes / 1048576d:N0} MiB";

    internal static bool Installed(AiFeature feature)
    {
        var folder = ModelDirectory(feature);
        try
        {
            if (!Directory.Exists(folder)) return false;
            LocalFiles.RequirePlainPath(Root);
            LocalFiles.RequirePlainPath(folder);
            return Spec(feature).Files.All(file =>
            {
                var info = new FileInfo(Path.Combine(folder, file.Name));
                return info.Exists && info.Length == file.Bytes && (info.Attributes & FileAttributes.ReparsePoint) == 0;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task InstallAsync(AiFeature feature, string? import, string mode,
        IProgress<string> progress, CancellationToken cancellation)
    {
        var spec = Spec(feature);
        var worker = RequireWorker(spec);
        progress.Report("Checking whether Windows can start the local AI worker…");
        await AiProcess.RunAsync(worker, ["--check-runtime"], true, null, cancellation);
        using var modelLease = LockModel(spec);
        var required = spec.InstalledBytes + (import is null ? spec.Archive?.Bytes ?? 0 : 0) + 32L * 1024 * 1024;
        var drive = new DriveInfo(Path.GetPathRoot(Root)!);
        if (drive.AvailableFreeSpace < required)
            throw new IOException($"Installing this model needs about {SizeLabel(required)} free while it is being checked.");
        var staging = Path.Combine(Root, ".install-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(staging, "model");
        var target = ModelDirectory(feature);
        var previous = Path.Combine(staging, "previous");
        PrepareDirectory(payload);
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Titanium/2.0");
            if (spec.Archive is { } bundle)
            {
                var archive = import is null ? Path.Combine(staging, bundle.Name) : LocalFiles.LocalPath(import);
                if (import is null) await DownloadAsync(http, bundle, archive, progress, cancellation);
                else await VerifyAsync(archive, bundle, cancellation);
                progress.Report("Extracting the verified Parakeet archive…");
                var tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
                await AiProcess.RunAsync(tar, ["-xf", archive, "-C", staging, .. spec.Files.Select(file => SpeechArchiveFolder + "/" + file.Name)],
                    true, null, cancellation);
                var unpacked = Path.Combine(staging, SpeechArchiveFolder);
                LocalFiles.RequirePlainPath(unpacked);
                foreach (var asset in spec.Files)
                {
                    var source = Path.Combine(unpacked, asset.Name);
                    await VerifyAsync(source, asset, cancellation);
                    File.Move(source, Path.Combine(payload, asset.Name));
                }
            }
            else
            {
                var folder = import is null ? null : LocalFiles.LocalPath(import);
                if (folder is not null) LocalFiles.RequirePlainPath(folder);
                foreach (var asset in spec.Files)
                {
                    var destination = Path.Combine(payload, asset.Name);
                    if (folder is null) await DownloadAsync(http, asset, destination, progress, cancellation);
                    else
                    {
                        var source = Path.Combine(folder, asset.Name);
                        if (!File.Exists(source) && asset.Name.StartsWith("model_", StringComparison.Ordinal))
                        {
                            var onnx = Path.Combine(folder, "onnx");
                            LocalFiles.RequirePlainPath(onnx);
                            source = Path.Combine(onnx, asset.Name);
                        }
                        await VerifyAsync(source, asset, cancellation);
                        await using var input = File.OpenRead(source);
                        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
                        await input.CopyToAsync(output, cancellation);
                    }
                }
            }
            progress.Report("Checking that the local model loads…");
            await RunAsync<JsonElement>(feature, new { probe = true }, mode, progress, cancellation, payload);
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
            {
                LocalFiles.RequirePlainPath(target);
                Directory.Move(target, previous);
            }
            try { Directory.Move(payload, target); }
            catch
            {
                if (Directory.Exists(previous)) Directory.Move(previous, target);
                throw;
            }
        }
        finally
        {
            if (!Directory.Exists(previous) || Directory.Exists(target))
                DeleteOwnedTree(Root, staging);
        }
    }

    internal static async Task<T> RunAsync<T>(AiFeature feature, object request, string mode,
        IProgress<string> progress, CancellationToken cancellation, string? staged = null)
    {
        var spec = Spec(feature);
        var executable = RequireWorker(spec);
        using var modelLease = staged is null ? LockModel(spec) : null;
        var directory = staged ?? ModelDirectory(feature);
        LocalFiles.RequirePlainPath(directory);
        foreach (var asset in spec.Files)
            await VerifyAsync(Path.Combine(directory, asset.Name), asset, cancellation);
        PrepareDirectory(Jobs);
        var job = Path.Combine(Jobs, Guid.NewGuid().ToString("N"));
        PrepareDirectory(job);
        try
        {
            var requestPath = Path.Combine(job, "request.json");
            var resultPath = Path.Combine(job, "result.json");
            var parameters = JsonSerializer.SerializeToElement(request, LocalFiles.CompactJson).EnumerateObject()
                .ToDictionary(property => property.Name, property => (object?)property.Value);
            parameters["modelDirectory"] = directory;
            parameters["mode"] = mode;
            LocalFiles.Write(requestPath, parameters);
            await AiProcess.RunAsync(executable, [requestPath, resultPath], mode == "quiet", progress, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (!File.Exists(resultPath)) throw new IOException("The local AI worker did not return a result.");
            using var result = File.OpenRead(resultPath);
            return await JsonSerializer.DeserializeAsync<T>(result, LocalFiles.Json, cancellation)
                ?? throw new InvalidDataException("The local AI worker returned an empty result.");
        }
        finally { DeleteOwnedTree(Jobs, job); }
    }

    private static string RequireWorker(ModelSpec spec)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Workers", spec.Worker, spec.Worker + ".exe");
        if (!File.Exists(path)) throw new FileNotFoundException("This Mercury installation is missing a local AI worker. Reinstall it with the Workers folder.");
        return path;
    }

    internal static void Remove(AiFeature feature)
    {
        if (!Directory.Exists(Root)) return;
        using var modelLease = LockModel(Spec(feature));
        DeleteOwnedTree(Root, ModelDirectory(feature));
    }

    private static FileStream LockModel(ModelSpec spec)
    {
        PrepareDirectory(Root);
        var path = Path.Combine(Root, spec.Folder + ".lock");
        if (File.Exists(path)) LocalFiles.RequirePlainPath(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("This model is in use in another Titanium window.", ex); }
    }

    private static void PrepareDirectory(string path)
    {
        Directory.CreateDirectory(path);
        LocalFiles.RequirePlainPath(path);
    }

    private static void DeleteOwnedTree(string root, string path)
    {
        if (!Directory.Exists(path) || !LocalFiles.IsWithin(root, path)) return;
        LocalFiles.RequirePlainPath(path);
        Directory.Delete(path, recursive: true);
    }

    private static async Task DownloadAsync(HttpClient http, ModelAsset asset, string destination,
        IProgress<string> progress, CancellationToken cancellation)
    {
        using var response = await http.GetAsync(asset.Url!, HttpCompletionOption.ResponseHeadersRead, cancellation);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellation);
        await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 128, true))
        {
            var buffer = new byte[1024 * 128];
            long total = 0, reported = -1;
            while (await input.ReadAsync(buffer, cancellation) is var count && count > 0)
            {
                total += count;
                if (total > asset.Bytes) throw new InvalidDataException($"The download is larger than expected for {asset.Name}.");
                await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
                var percent = total * 100 / asset.Bytes;
                if (percent != reported)
                {
                    progress.Report($"Downloading {asset.Name} · {percent}% ({SizeLabel(total)} of {SizeLabel(asset.Bytes)})");
                    reported = percent;
                }
            }
        }
        await VerifyAsync(destination, asset, cancellation);
    }

    private static async Task VerifyAsync(string path, ModelAsset asset, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing model file {asset.Name}.", path);
        LocalFiles.RequirePlainPath(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true);
        if (input.Length != asset.Bytes ||
            !Convert.ToHexString(await SHA256.HashDataAsync(input, cancellation)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Model integrity check failed for {asset.Name}. Install or repair this model in Settings.");
    }
}
