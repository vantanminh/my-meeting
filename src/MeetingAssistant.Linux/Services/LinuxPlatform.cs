using System.Text.Json;
using MeetingAssistant.Models;

namespace MeetingAssistant.Services;

public interface IMeetingRepository
{
    Task<IReadOnlyList<Meeting>> LoadAsync();
    Task SaveAsync(IReadOnlyCollection<Meeting> meetings);
}

public sealed class AudioLevelsEventArgs : EventArgs
{
    public AudioLevelsEventArgs(double microphone, double systemAudio, string activeSpeaker)
    {
        Microphone = microphone;
        SystemAudio = systemAudio;
        ActiveSpeaker = activeSpeaker;
    }

    public double Microphone { get; }
    public double SystemAudio { get; }
    public string ActiveSpeaker { get; }
}

public interface IAudioCaptureService : IDisposable
{
    string CaptureProvider { get; }
    bool IsCapturing { get; }
    bool IsPaused { get; }
    TimeSpan Elapsed { get; }
    event EventHandler<AudioLevelsEventArgs>? LevelsChanged;
    Task StartAsync(AudioConfiguration configuration, CancellationToken cancellationToken = default);
    Task PauseAsync();
    Task ResumeAsync();
    Task<RecordingData> StopAsync();
    Task<DeviceTestResult> TestAsync(AudioConfiguration configuration, CancellationToken cancellationToken = default);
}

public sealed class DeviceTestResult
{
    public DeviceTestResult(bool success, string message, double microphoneLevel, double systemAudioLevel)
    {
        Success = success;
        Message = message;
        MicrophoneLevel = microphoneLevel;
        SystemAudioLevel = systemAudioLevel;
    }

    public bool Success { get; }
    public string Message { get; }
    public double MicrophoneLevel { get; }
    public double SystemAudioLevel { get; }
}

public sealed record ProcessingProgress(int Percent, int StageIndex, string Stage, string Message, bool ShowPercent = true)
{
    public string? Detail { get; init; }
    public object[] DetailArgs { get; init; } = [];
}

public sealed record ProcessingResult(Meeting Meeting);

public sealed class MeetingProcessingRequest
{
    public required RecordingData Recording { get; init; }
    public required Meeting Meeting { get; init; }
    public string? TranscriptionLanguage { get; init; }
    public Func<Meeting, CancellationToken, Task>? Persist { get; init; }
    public Func<bool>? StillExists { get; init; }
}

public interface IMeetingIntelligenceService
{
    string ProviderLabel { get; }

    Task<ProcessingResult> ProcessAsync(
        RecordingData recording,
        IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default);

    Task<ProcessingResult> ProcessMeetingAsync(
        MeetingProcessingRequest request,
        IProgress<ProcessingProgress> progress,
        CancellationToken cancellationToken = default)
        => ProcessAsync(request.Recording, progress, cancellationToken);

    Task<MeetingSummary> SummarizeAsync(
        Meeting meeting,
        CancellationToken cancellationToken = default);
}

public sealed class JsonWorkspaceException : Exception
{
    public JsonWorkspaceException(string message) : base(message) { }
}

/// <summary>
/// Linux stores workspace JSON as plain UTF-8 because DPAPI is Windows-only.
/// Files live under the user's private XDG data directory and are created with user-only permissions.
/// </summary>
public static class ProtectedWorkspaceStore
{
    public static async Task WriteAsync(string path, string json)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(path, json);
        TrySetUserOnlyPermissions(path);
    }

    public static async Task<string> ReadAsync(string path)
        => await File.ReadAllTextAsync(path);

    public static bool LooksProtected(ReadOnlySpan<byte> data) => false;

    private static void TrySetUserOnlyPermissions(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class LinuxSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly object Gate = new();
    private static LinuxSettings? _current;

    public string? AssemblyAiApiKey { get; set; }
    public string? OpenAiApiKey { get; set; }
    public string? TranscriptionModel { get; set; }
    public string? SummaryModel { get; set; }
    public string? TranscriptionLanguage { get; set; }
    public string? TranscriptionProvider { get; set; }

    public static LinuxSettings Current => Load();

    public static LinuxSettings Load()
    {
        lock (Gate)
        {
            if (_current is not null) return _current;
            try
            {
                if (File.Exists(AppPaths.SettingsPath))
                {
                    _current = JsonSerializer.Deserialize<LinuxSettings>(File.ReadAllText(AppPaths.SettingsPath), JsonOptions) ?? new LinuxSettings();
                    return _current;
                }
            }
            catch (IOException)
            {
            }
            catch (JsonException)
            {
            }

            _current = new LinuxSettings();
            return _current;
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.SettingsPath)!);
            File.WriteAllText(AppPaths.SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try
                {
                    File.SetUnixFileMode(AppPaths.SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            _current = this;
        }
    }
}

public sealed class AssemblyAiConfiguration
{
    public const string ApiKeyEnvironmentVariable = "ASSEMBLYAI_API_KEY";
    public const string ScopedApiKeyEnvironmentVariable = "MEETING_ASSISTANT_ASSEMBLYAI_API_KEY";
    public const string SpeechModelsEnvironmentVariable = "MEETING_ASSISTANT_ASSEMBLYAI_SPEECH_MODELS";
    public const string ProviderEnvironmentVariable = "MEETING_TRANSCRIPTION_PROVIDER";
    public const string ScopedProviderEnvironmentVariable = "MEETING_ASSISTANT_TRANSCRIPTION_PROVIDER";
    public const string DefaultProvider = "assemblyai";
    public static readonly string[] DefaultSpeechModels = ["universal-3-5-pro", "universal-2"];

    private readonly LinuxSettings _settings;

    public AssemblyAiConfiguration(LinuxSettings? settings = null) => _settings = settings ?? LinuxSettings.Current;

    public string? ApiKey => FirstValue(
        ReadEnvironment(ScopedApiKeyEnvironmentVariable),
        ReadEnvironment(ApiKeyEnvironmentVariable),
        _settings.AssemblyAiApiKey);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public string Provider => (FirstValue(
        ReadEnvironment(ScopedProviderEnvironmentVariable),
        ReadEnvironment(ProviderEnvironmentVariable),
        _settings.TranscriptionProvider,
        DefaultProvider) ?? DefaultProvider).ToLowerInvariant();

    public IReadOnlyList<string> SpeechModels
    {
        get
        {
            var configured = ReadEnvironment(SpeechModelsEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(configured)) return DefaultSpeechModels;
            var models = configured
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return models.Length == 0 ? DefaultSpeechModels : models;
        }
    }

    public string ApiKeySource
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ReadEnvironment(ScopedApiKeyEnvironmentVariable))) return ScopedApiKeyEnvironmentVariable;
            if (!string.IsNullOrWhiteSpace(ReadEnvironment(ApiKeyEnvironmentVariable))) return ApiKeyEnvironmentVariable;
            if (!string.IsNullOrWhiteSpace(_settings.AssemblyAiApiKey)) return "Linux settings";
            return "Not configured";
        }
    }

    public void SaveUserEnvironment(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return;
        _settings.AssemblyAiApiKey = apiKey.Trim();
        _settings.Save();
    }

    public void ClearScopedApiKey()
    {
        _settings.AssemblyAiApiKey = null;
        _settings.Save();
    }

    private static string? ReadEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? FirstValue(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}

public sealed class OpenAiConfiguration
{
    public const string ApiKeyEnvironmentVariable = "OPENAI_API_KEY";
    public const string ScopedApiKeyEnvironmentVariable = "MEETING_ASSISTANT_OPENAI_API_KEY";
    public const string TranscriptionModelEnvironmentVariable = "MEETING_ASSISTANT_OPENAI_TRANSCRIPTION_MODEL";
    public const string SummaryModelEnvironmentVariable = "MEETING_ASSISTANT_OPENAI_SUMMARY_MODEL";
    public const string SummaryModelAliasEnvironmentVariable = "MEETING_SUMMARY_MODEL";
    public const string DefaultTranscriptionModel = "gpt-4o-transcribe";
    public const string DefaultSummaryModel = "gpt-6-luna";
    public const string TranscriptionLanguageEnvironmentVariable = "MEETING_ASSISTANT_OPENAI_TRANSCRIPTION_LANGUAGE";

    private readonly LinuxSettings _settings;

    public OpenAiConfiguration(LinuxSettings? settings = null) => _settings = settings ?? LinuxSettings.Current;

    public string? ApiKey => FirstValue(
        ReadEnvironment(ScopedApiKeyEnvironmentVariable),
        ReadEnvironment(ApiKeyEnvironmentVariable),
        _settings.OpenAiApiKey);

    public string TranscriptionModel => FirstValue(
        ReadEnvironment(TranscriptionModelEnvironmentVariable),
        _settings.TranscriptionModel,
        DefaultTranscriptionModel) ?? DefaultTranscriptionModel;

    public string SummaryModel => FirstValue(
        ReadEnvironment(SummaryModelEnvironmentVariable),
        ReadEnvironment(SummaryModelAliasEnvironmentVariable),
        _settings.SummaryModel,
        DefaultSummaryModel) ?? DefaultSummaryModel;

    public string TranscriptionLanguage => FirstValue(
        ReadEnvironment(TranscriptionLanguageEnvironmentVariable),
        _settings.TranscriptionLanguage,
        "auto") ?? "auto";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public string ApiKeySource
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ReadEnvironment(ScopedApiKeyEnvironmentVariable))) return ScopedApiKeyEnvironmentVariable;
            if (!string.IsNullOrWhiteSpace(ReadEnvironment(ApiKeyEnvironmentVariable))) return ApiKeyEnvironmentVariable;
            if (!string.IsNullOrWhiteSpace(_settings.OpenAiApiKey)) return "Linux settings";
            return "Not configured";
        }
    }

    public void SaveUserEnvironment(string apiKey, string transcriptionModel, string summaryModel)
    {
        if (!string.IsNullOrWhiteSpace(apiKey)) _settings.OpenAiApiKey = apiKey.Trim();
        if (!string.IsNullOrWhiteSpace(transcriptionModel)) _settings.TranscriptionModel = transcriptionModel.Trim();
        if (!string.IsNullOrWhiteSpace(summaryModel)) _settings.SummaryModel = summaryModel.Trim();
        _settings.Save();
    }

    public Task SaveUserEnvironmentAsync(string apiKey, string transcriptionModel, string summaryModel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SaveUserEnvironment(apiKey, transcriptionModel, summaryModel);
        return Task.CompletedTask;
    }

    public void ClearScopedApiKey()
    {
        _settings.OpenAiApiKey = null;
        _settings.Save();
    }

    private static string? ReadEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? FirstValue(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}


public static class TranscriptRepair
{
    public static IReadOnlyList<TranscriptSegment> CollapseOverlaps(
        IReadOnlyList<TranscriptSegment> segments,
        TimeSpan? window = null)
    {
        var tolerance = window ?? TimeSpan.FromSeconds(1.2);
        var ordered = segments.OrderBy(segment => segment.Start).ThenBy(segment => segment.SpeakerName).ToList();
        var kept = new List<TranscriptSegment>();

        foreach (var segment in ordered)
        {
            var duplicate = kept.LastOrDefault(existing =>
                existing.SpeakerId != segment.SpeakerId
                && Math.Abs((existing.Start - segment.Start).TotalSeconds) <= tolerance.TotalSeconds
                && Similar(existing.Text, segment.Text));

            if (duplicate is null)
            {
                kept.Add(segment);
                continue;
            }

            if (IsPreferredHost(segment) && !IsPreferredHost(duplicate))
            {
                kept.Remove(duplicate);
                kept.Add(segment);
            }
        }

        return kept.OrderBy(segment => segment.Start).ToList();
    }

    private static bool IsPreferredHost(TranscriptSegment segment)
        => segment.SpeakerName.Contains("You", StringComparison.OrdinalIgnoreCase)
            || segment.SpeakerId.Contains("you", StringComparison.OrdinalIgnoreCase);

    private static bool Similar(string left, string right)
    {
        if (string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        var a = Normalize(left);
        var b = Normalize(right);
        if (a.Length == 0 || b.Length == 0) return false;
        return a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string value)
        => new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
