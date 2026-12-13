using MeetingAssistant.Models;
using MeetingAssistant.Services;

var failures = new List<string>();
var root = Path.Combine(Path.GetTempPath(), $"ma-linux-smoke-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
try
{
    var micPath = Path.Combine(root, "microphone.wav");
    var systemPath = Path.Combine(root, "system-audio.wav");
    WriteSineWave(micPath, frequency: 440, milliseconds: 1200);
    WriteSineWave(systemPath, frequency: 660, milliseconds: 1200);

    var recording = new RecordingData
    {
        Title = "Linux smoke",
        StartedAt = DateTimeOffset.Now.AddSeconds(-2),
        Duration = TimeSpan.FromMilliseconds(1200),
        MicrophonePath = micPath,
        SystemAudioPath = systemPath,
        SessionDirectory = root,
        Configuration = new AudioConfiguration { Title = "Linux smoke" }
    };

    var progressValues = new List<double>();
    using var prepared = MeetingAudioPreparation.Prepare(
        recording,
        CancellationToken.None,
        new InlineProgress<double>(value => progressValues.Add(value)),
        compress: true);

    if (!File.Exists(prepared.Path)) failures.Add("prepared upload audio missing");
    if (!File.Exists(prepared.WavPath)) failures.Add("prepared mix WAV missing");
    if (prepared.DurationMs < 900 || prepared.DurationMs > 1600) failures.Add($"unexpected duration {prepared.DurationMs} ms");
    if (!prepared.Path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !prepared.Path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)) failures.Add("prepared upload should be portable WAV or MP3");
    if (new FileInfo(prepared.Path).Length <= 44) failures.Add("prepared upload is empty");
    if (progressValues.Count == 0 || Math.Abs(progressValues[^1] - 1) > 0.001) failures.Add("audio preparation did not report completion");

    var settings = new LinuxSettings
    {
        AssemblyAiApiKey = "smoke-assemblyai",
        OpenAiApiKey = "smoke-openai",
        SummaryModel = "smoke-summary-model"
    };
    var assemblyAi = new AssemblyAiConfiguration(settings);
    var openAi = new OpenAiConfiguration(settings);
    var summaryHttp = new HttpClient(new StaticOpenAiHandler());
    var processor = new MeetingProcessingService(
        assemblyAi,
        openAi,
        new FakeTranscriptionService(),
        new MeetingSummaryService(openAi, summaryHttp, retryDelay: TimeSpan.Zero),
        new OpenAiMeetingIntelligenceService(openAi, httpClient: new HttpClient(new StaticOpenAiHandler())));

    var processingProgress = new List<ProcessingProgress>();
    var processed = await processor.ProcessAsync(
        recording,
        new InlineProgress<ProcessingProgress>(value => processingProgress.Add(value)),
        CancellationToken.None);
    processed.Meeting.EnsureCollections();
    if (processed.Meeting.ProcessingPhase != ProcessingPhase.Completed) failures.Add($"processing phase was {processed.Meeting.ProcessingPhase}");
    if (processed.Meeting.Transcript.Count != 2) failures.Add("deterministic transcript was not applied");
    if (!string.Equals(processed.Meeting.Summary.Overview, "The team confirmed the native Fedora recording workflow.", StringComparison.Ordinal)) failures.Add("deterministic summary was not applied");
    if (processingProgress.Count == 0 || processingProgress[^1].Percent != 100) failures.Add("processing did not report completion");

    var workspacePath = Path.Combine(root, "workspace.json");
    await ProtectedWorkspaceStore.WriteAsync(workspacePath, "{\"ok\":true}");
    var workspace = await ProtectedWorkspaceStore.ReadAsync(workspacePath);
    if (workspace != "{\"ok\":true}") failures.Add("workspace store round trip failed");

    if (failures.Count > 0)
    {
        Console.Error.WriteLine("Linux smoke checks failed:");
        foreach (var failure in failures) Console.Error.WriteLine(" - " + failure);
        return 1;
    }

    Console.WriteLine($"Linux smoke checks passed ({Path.GetExtension(prepared.Path)})");
    return 0;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { }
}

static void WriteSineWave(string path, double frequency, int milliseconds)
{
    const int sampleRate = 48_000;
    var samples = sampleRate * milliseconds / 1000;
    using var stream = File.Create(path);
    using var writer = new BinaryWriter(stream);
    var dataBytes = samples * 2 * 2;
    writer.Write("RIFF"u8.ToArray());
    writer.Write(36 + dataBytes);
    writer.Write("WAVE"u8.ToArray());
    writer.Write("fmt "u8.ToArray());
    writer.Write(16);
    writer.Write((short)1);
    writer.Write((short)2);
    writer.Write(sampleRate);
    writer.Write(sampleRate * 2 * 2);
    writer.Write((short)(2 * 2));
    writer.Write((short)16);
    writer.Write("data"u8.ToArray());
    writer.Write(dataBytes);
    for (var index = 0; index < samples; index++)
    {
        var value = (short)(Math.Sin(index * frequency * Math.PI * 2 / sampleRate) * 12000);
        writer.Write(value);
        writer.Write(value);
    }
}


sealed class FakeTranscriptionService : ITranscriptionService
{
    public string ProviderName => "deterministic-test";
    public bool IsConfigured => true;

    public async Task<TranscriptResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(request.AudioPath) || new FileInfo(request.AudioPath).Length <= 44)
            throw new MeetingProcessingException("Prepared audio was missing in the smoke test.");
        if (request.JobSubmitted is not null) await request.JobSubmitted("smoke-job", cancellationToken);
        request.Progress?.Report(new TranscriptionProgress(TranscriptionStage.Queued));
        request.Progress?.Report(new TranscriptionProgress(TranscriptionStage.Transcribing));
        return new TranscriptResult(
            "Hello from Fedora. Native recording is working.",
            "en",
            request.AudioDurationMs,
            [
                new TranscriptSegmentResult("A", 0, 600, "Hello from Fedora."),
                new TranscriptSegmentResult("B", 600, 1200, "Native recording is working.")
            ],
            ProviderName,
            "smoke-job",
            "deterministic");
    }
}

sealed class StaticOpenAiHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var notes = System.Text.Json.JsonSerializer.Serialize(new
        {
            title = "Linux smoke meeting",
            summary = "The team confirmed the native Fedora recording workflow.",
            keyPoints = new[] { "Native audio preparation produced valid WAV input." },
            decisions = new[] { "Use the deterministic smoke result for verification." },
            actionItems = Array.Empty<object>(),
            deadlines = Array.Empty<object>(),
            openQuestions = Array.Empty<string>(),
            importantMoments = Array.Empty<string>()
        });
        var body = System.Text.Json.JsonSerializer.Serialize(new { output_text = notes });
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        });
    }
}

sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public InlineProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
