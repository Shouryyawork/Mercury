using System.Text;
using System.Text.Json;
using Foldwell.Speech;
using NAudio.Wave;
using SherpaOnnx;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
Console.OutputEncoding = Encoding.UTF8;

try
{
    if (args is ["--check-runtime"]) return 0;
    if (args.Length != 2)
        throw new ArgumentException("Provide the transcription request and response file paths.");

    var requestPath = Path.GetFullPath(args[0]);
    var responsePath = Path.GetFullPath(args[1]);
    var request = JsonSerializer.Deserialize<SpeechRequest>(File.ReadAllText(requestPath), json)
        ?? throw new InvalidDataException("The transcription request is empty.");
    ArgumentException.ThrowIfNullOrWhiteSpace(request.ModelDirectory);
    var modelDirectory = Path.GetFullPath(request.ModelDirectory);
    var threads = request.Mode switch
    {
        null or "quiet" => Math.Min(2, Environment.ProcessorCount),
        "fast" => Math.Min(6, Environment.ProcessorCount),
        _ => throw new InvalidDataException("Unknown transcription processing mode.")
    };

    SpeechResponse result;
    if (request.Probe)
    {
        using var recognizer = LoadRecognizer(modelDirectory, threads);
        Decode(recognizer, 16_000, new float[8_000]);
        result = new SpeechResponse("", []);
    }
    else
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WavPath);
        using var wave = new WaveFileReader(Path.GetFullPath(request.WavPath));
        var samples = wave.ToSampleProvider();
        result = Transcribe(samples, modelDirectory, threads);
    }

    using var responseFile = new FileStream(responsePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    JsonSerializer.Serialize(responseFile, result, json);
    return 0;
}
catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
{
    Console.Error.WriteLine("The speech runtime could not load. Check that the Windows x64 Mercury package is complete.");
    return 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static OfflineRecognizer LoadRecognizer(string modelDirectory, int threads)
{
    var configuration = new OfflineRecognizerConfig();
    configuration.ModelConfig.ModelType = "nemo_transducer";
    configuration.ModelConfig.Transducer.Encoder = "encoder.int8.onnx";
    configuration.ModelConfig.Transducer.Decoder = "decoder.int8.onnx";
    configuration.ModelConfig.Transducer.Joiner = "joiner.int8.onnx";
    configuration.ModelConfig.Tokens = "tokens.txt";
    configuration.ModelConfig.NumThreads = threads;
    configuration.ModelConfig.Provider = "cpu";

    foreach (var filename in new[] { configuration.ModelConfig.Transducer.Encoder,
        configuration.ModelConfig.Transducer.Decoder, configuration.ModelConfig.Transducer.Joiner,
        configuration.ModelConfig.Tokens })
    {
        if (!File.Exists(Path.Combine(modelDirectory, filename)))
            throw new FileNotFoundException($"The Parakeet model is missing {filename}. Repair the model in AI settings.");
    }

    Console.WriteLine("Loading Parakeet locally…");
    // Sherpa's .NET binding marshals model paths through ANSI on Windows. Relative
    // names also work when the selected model directory contains Unicode.
    var originalDirectory = Environment.CurrentDirectory;
    try
    {
        Environment.CurrentDirectory = modelDirectory;
        return new OfflineRecognizer(configuration);
    }
    finally
    {
        Environment.CurrentDirectory = originalDirectory;
    }
}

static SpeechResponse Transcribe(ISampleProvider samples, string modelDirectory, int threads)
{
    using var passages = SpeechPassages.Read(samples).GetEnumerator();
    if (!passages.MoveNext())
        return new SpeechResponse("", []);

    using var recognizer = LoadRecognizer(modelDirectory, threads);
    var segments = new List<SpeechSegment>();
    do
    {
        var passage = passages.Current;
        var through = TimeSpan.FromSeconds(Math.Floor(passage.EndSeconds));
        Console.WriteLine($"Transcribing audio through {through:c}…");
        var text = Decode(recognizer, samples.WaveFormat.SampleRate, passage.Samples);
        if (text.Length != 0)
            segments.Add(new SpeechSegment(passage.StartSeconds, passage.EndSeconds, text));
    }
    while (passages.MoveNext());

    return new SpeechResponse(string.Join(Environment.NewLine, segments.Select(segment => segment.Text)), segments);
}

static string Decode(OfflineRecognizer recognizer, int sampleRate, float[] waveform)
{
    using var stream = recognizer.CreateStream();
    if (stream.Handle == IntPtr.Zero)
        throw new InvalidDataException("Parakeet could not start decoding. Repair the model in AI settings.");

    stream.AcceptWaveform(sampleRate, waveform);
    recognizer.Decode(stream);
    return stream.Result.Text.Trim();
}

internal sealed record SpeechRequest(string ModelDirectory, string? WavPath, string? Mode, bool Probe = false);
internal sealed record SpeechSegment(double StartSeconds, double EndSeconds, string Text);
internal sealed record SpeechResponse(string Text, IReadOnlyList<SpeechSegment> Segments);
