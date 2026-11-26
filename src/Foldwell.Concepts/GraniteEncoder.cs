using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Tokenizers.DotNet;

namespace Foldwell.Concepts;

internal sealed class GraniteEncoder(string modelDirectory, bool fast, string? cacheDirectory) : IDisposable
{
    private const int Dimensions = 384;
    private const uint ClsToken = 50281;
    private const uint SepToken = 50282;
    private const long PadToken = 50283;
    private const string OutputName = "sentence_embedding";
    private const int CacheLimit = 4096;
    private readonly string? cachePath = string.IsNullOrWhiteSpace(cacheDirectory)
        ? null : Path.Combine(cacheDirectory, "granite-r2-q8-1dc7835-v1");
    private readonly Dictionary<string, float[]> memoryCache = new(StringComparer.Ordinal);
    private Tokenizer? tokenizer;
    private InferenceSession? session;
    private bool wroteCache;

    public uint[] Tokenize(string text)
    {
        tokenizer ??= new Tokenizer(Path.Combine(modelDirectory, "tokenizer.json"));
        var tokens = tokenizer.Encode(text);
        if (tokens.Length < 2 || tokens[0] != ClsToken || tokens[^1] != SepToken)
            throw new InvalidDataException("The installed Granite tokenizer did not return the expected CLS and SEP tokens.");
        return tokens;
    }

    public float[][] Embed(IReadOnlyList<uint[]> inputs)
    {
        var keys = new string[inputs.Count];
        var missing = new Dictionary<string, uint[]>(StringComparer.Ordinal);
        for (var index = 0; index < inputs.Count; index++)
        {
            var tokens = inputs[index];
            if (tokens.Length > 8192)
                throw new InvalidDataException("A Granite input exceeded its 8,192-token context.");
            var key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(tokens.AsSpan())));
            keys[index] = key;
            if (memoryCache.ContainsKey(key) || missing.ContainsKey(key))
                continue;
            var cached = ReadCache(key);
            if (cached is not null)
                memoryCache.Add(key, cached);
            else
                missing.Add(key, tokens);
        }

        if (missing.Count > 0)
        {
            var sorted = missing.OrderBy(entry => entry.Value.Length).ToArray();
            var batchLimit = fast ? 16 : 8;
            var tokenLimit = fast ? 1152 : 576;
            for (var start = 0; start < sorted.Length;)
            {
                var count = 1;
                while (count < batchLimit && start + count < sorted.Length &&
                    sorted[start + count].Value.Length * (count + 1) <= tokenLimit)
                    count++;

                RunBatch(sorted.AsSpan(start, count));
                start += count;
            }
        }

        return keys.Select(key => memoryCache[key]).ToArray();
    }

    private void RunBatch(ReadOnlySpan<KeyValuePair<string, uint[]>> batch)
    {
        session ??= LoadModel();
        var width = batch[^1].Value.Length;
        var ids = new long[batch.Length * width];
        var mask = new long[ids.Length];
        Array.Fill(ids, PadToken);
        for (var row = 0; row < batch.Length; row++)
        {
            var tokens = batch[row].Value;
            var offset = row * width;
            for (var column = 0; column < tokens.Length; column++)
                ids[offset + column] = tokens[column];
            Array.Fill(mask, 1L, offset, tokens.Length);
        }

        long[] shape = [batch.Length, width];
        using var idTensor = OrtValue.CreateTensorValueFromMemory(ids, shape);
        using var maskTensor = OrtValue.CreateTensorValueFromMemory(mask, shape);
        using var runOptions = new RunOptions();
        using var output = session.Run(runOptions, new Dictionary<string, OrtValue>
        {
            ["input_ids"] = idTensor,
            ["attention_mask"] = maskTensor
        }, [OutputName]);

        // This export already applies the CLS pooling in IBM's 1_Pooling/config.json.
        var values = output[0].GetTensorDataAsSpan<float>();
        if (values.Length != batch.Length * Dimensions)
            throw new InvalidDataException("The installed model did not return 384-value Granite embeddings.");

        for (var row = 0; row < batch.Length; row++)
        {
            var vector = values.Slice(row * Dimensions, Dimensions).ToArray();
            if (!Normalize(vector))
                throw new InvalidDataException("Granite returned an invalid embedding.");
            var key = batch[row].Key;
            memoryCache.Add(key, vector);
            WriteCache(key, vector);
        }
    }

    private InferenceSession LoadModel()
    {
        Console.WriteLine("Loading the local Granite model.");
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = new SessionOptions
        {
            IntraOpNumThreads = fast ? Math.Clamp(Environment.ProcessorCount / 2, 1, 8) : 2,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", fast ? "1" : "0");
        options.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
        return new InferenceSession(Path.Combine(modelDirectory, "model_quantized.onnx"), options);
    }

    private float[]? ReadCache(string key)
    {
        if (cachePath is null)
            return null;
        try
        {
            var bytes = File.ReadAllBytes(Path.Combine(cachePath, key + ".vec"));
            if (bytes.Length != Dimensions * sizeof(float))
                return null;
            var vector = MemoryMarshal.Cast<byte, float>(bytes).ToArray();
            return Normalize(vector) ? vector : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private void WriteCache(string key, float[] vector)
    {
        if (cachePath is null)
            return;
        var target = Path.Combine(cachePath, key + ".vec");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(cachePath);
            File.WriteAllBytes(temporary, MemoryMarshal.AsBytes(vector.AsSpan()));
            File.Move(temporary, target, overwrite: true);
            wroteCache = true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool Normalize(Span<float> vector)
    {
        var magnitude = MathF.Sqrt(Cosine(vector, vector));
        if (!float.IsFinite(magnitude) || magnitude <= 0)
            return false;
        for (var index = 0; index < vector.Length; index++)
            vector[index] /= magnitude;
        return true;
    }

    internal static float Cosine(ReadOnlySpan<float> first, ReadOnlySpan<float> second)
    {
        return System.Numerics.Tensors.TensorPrimitives.Dot(first, second);
    }

    public void Dispose()
    {
        session?.Dispose();
        tokenizer?.Dispose();
        if (!wroteCache || cachePath is null)
            return;
        try
        {
            var entries = new DirectoryInfo(cachePath).GetFiles("*.vec");
            if (entries.Length > CacheLimit)
                foreach (var stale in entries.OrderByDescending(file => file.LastWriteTimeUtc).Skip(CacheLimit))
                    stale.Delete();
            foreach (var orphan in new DirectoryInfo(cachePath).EnumerateFiles("*.tmp"))
                if (orphan.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1))
                    orphan.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
