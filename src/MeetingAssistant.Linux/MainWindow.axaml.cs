using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MeetingAssistant.Models;
using MeetingAssistant.Services;

namespace MeetingAssistant.Linux;

public partial class MainWindow : Window
{
    private readonly PulseAudioCaptureService _capture = new();
    private readonly MeetingProcessingService _processor;
    private readonly JsonMeetingRepository _repository = new();
    private readonly List<Meeting> _meetings = [];
    private readonly ObservableCollection<string> _meetingRows = [];
    private readonly DispatcherTimer _timer;
    private bool _processing;
    private Meeting? _selectedMeeting;

    public MainWindow()
    {
        InitializeComponent();
        AppPaths.SetCurrentUser(null);
        RestrictWorkspacePermissions();
        var settings = LinuxSettings.Current;
        var assemblyAi = new AssemblyAiConfiguration(settings);
        var openAi = new OpenAiConfiguration(settings);
        _processor = new MeetingProcessingService(
            assemblyAi,
            openAi,
            new AssemblyAiTranscriptionService(assemblyAi, new HttpClient()),
            new MeetingSummaryService(openAi, new HttpClient()),
            new OpenAiMeetingIntelligenceService(openAi));
        MeetingsList.ItemsSource = _meetingRows;
        ProviderText.Text = _processor.ProviderLabel + " · " + _capture.CaptureProvider;
        UpdateSettingsPanel();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => UpdateRecordingClock();
        Opened += async (_, _) => await LoadMeetingsAsync();
        Closing += (_, _) => _capture.Dispose();
    }

    private static void RestrictWorkspacePermissions()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        foreach (var directory in new[] { AppPaths.RootDirectory, AppPaths.DataDirectory, AppPaths.RecordingsDirectory })
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task LoadMeetingsAsync()
    {
        try
        {
            var meetings = await _repository.LoadAsync();
            _meetings.Clear();
            _meetings.AddRange(meetings.OrderByDescending(meeting => meeting.StartedAt));
            RebuildMeetingRows();
            LibraryStatusText.Text = _meetings.Count == 0 ? "No meetings yet" : $"{_meetings.Count} meetings stored locally";
            if (_meetings.Count > 0) MeetingsList.SelectedIndex = 0;
        }
        catch (Exception exception)
        {
            LibraryStatusText.Text = "Could not load meetings: " + exception.Message;
        }
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            StartButton.IsEnabled = false;
            var title = string.IsNullOrWhiteSpace(MeetingTitleBox.Text) ? "Untitled meeting" : MeetingTitleBox.Text.Trim();
            var configuration = new AudioConfiguration
            {
                Title = title,
                Microphone = "Default microphone",
                SystemAudio = "Default system audio",
                SampleRate = 48_000,
                Quality = "Balanced · 48 kHz"
            };
            await Task.Run(() => _capture.StartAsync(configuration));
            PauseButton.IsEnabled = true;
            StopButton.IsEnabled = true;
            RecordingStateText.Text = "Recording";
            _timer.Start();
        }
        catch (Exception exception)
        {
            StartButton.IsEnabled = true;
            ProcessingText.Text = exception.Message;
        }
    }

    private async void Pause_Click(object? sender, RoutedEventArgs e)
    {
        if (!_capture.IsCapturing) return;
        if (_capture.IsPaused)
        {
            await _capture.ResumeAsync();
            PauseButton.Content = "Pause";
            RecordingStateText.Text = "Recording";
        }
        else
        {
            await _capture.PauseAsync();
            PauseButton.Content = "Resume";
            RecordingStateText.Text = "Paused";
        }
    }

    private async void Stop_Click(object? sender, RoutedEventArgs e)
    {
        if (!_capture.IsCapturing || _processing) return;
        try
        {
            _processing = true;
            StopButton.IsEnabled = false;
            PauseButton.IsEnabled = false;
            RecordingStateText.Text = "Finishing recording";
            var recording = await _capture.StopAsync();
            _timer.Stop();
            TimerText.Text = "00:00";
            RecordingStateText.Text = "Processing";
            await ProcessRecordingAsync(recording);
        }
        catch (Exception exception)
        {
            ProcessingText.Text = exception.Message;
            RecordingStateText.Text = "Idle";
            StartButton.IsEnabled = true;
        }
        finally
        {
            _processing = false;
        }
    }

    private async Task ProcessRecordingAsync(RecordingData recording)
    {
        var meeting = new Meeting
        {
            Title = string.IsNullOrWhiteSpace(recording.Title) ? "Untitled meeting" : recording.Title.Trim(),
            StartedAt = recording.StartedAt,
            Duration = recording.Duration,
            MicrophonePath = recording.MicrophonePath,
            SystemAudioPath = recording.SystemAudioPath,
            SessionDirectory = recording.SessionDirectory,
            AudioSources = $"{recording.Configuration.Microphone} + {recording.Configuration.SystemAudio}",
            Status = MeetingStatus.Processing,
            ProcessingPhase = ProcessingPhase.Queued
        };
        _meetings.Insert(0, meeting);
        await SaveMeetingsAsync();
        RebuildMeetingRows();
        MeetingsList.SelectedIndex = 0;
        await ProcessMeetingAsync(meeting, recording);
    }

    private async Task ProcessMeetingAsync(Meeting meeting, RecordingData recording)
    {
        ProcessingBar.IsVisible = true;
        ProcessingBar.Value = 0;
        ProcessingText.Text = "Preparing audio";
        var progress = new Progress<ProcessingProgress>(value =>
        {
            ProcessingBar.Value = Math.Clamp(value.Percent, 0, 100);
            ProcessingText.Text = $"{value.Stage}: {value.Message}";
        });
        try
        {
            var request = new MeetingProcessingRequest
            {
                Recording = recording,
                Meeting = meeting,
                TranscriptionLanguage = new OpenAiConfiguration().TranscriptionLanguage,
                Persist = async (_, _) => await SaveMeetingsAsync()
            };
            var result = await Task.Run(() => _processor.ProcessMeetingAsync(request, progress));
            meeting.CopyCompletionState(result.Meeting);
            await SaveMeetingsAsync();
            ProcessingBar.Value = 100;
            ProcessingText.Text = "Transcript and notes are ready.";
        }
        catch (Exception exception)
        {
            meeting.Status = MeetingStatus.Failed;
            meeting.ProcessingPhase = ProcessingPhase.Failed;
            meeting.ProcessingError = exception.Message;
            await SaveMeetingsAsync();
            ProcessingText.Text = exception.Message;
        }
        finally
        {
            ProcessingBar.IsVisible = false;
            StartButton.IsEnabled = true;
            RecordingStateText.Text = "Idle";
            RebuildMeetingRows();
            SelectMeeting(meeting);
        }
    }

    private async void Retry_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedMeeting is null || _processing) return;
        var meeting = _selectedMeeting;
        var recording = new RecordingData
        {
            Title = meeting.Title,
            StartedAt = meeting.StartedAt,
            Duration = meeting.Duration,
            Configuration = new AudioConfiguration { Title = meeting.Title },
            MicrophonePath = meeting.MicrophonePath,
            SystemAudioPath = meeting.SystemAudioPath,
            SessionDirectory = meeting.SessionDirectory
        };
        _processing = true;
        try
        {
            await ProcessMeetingAsync(meeting, recording);
        }
        finally
        {
            _processing = false;
        }
    }

    private void SaveKeys_Click(object? sender, RoutedEventArgs e)
    {
        var settings = LinuxSettings.Current;
        if (!string.IsNullOrWhiteSpace(AssemblyKeyBox.Text)) settings.AssemblyAiApiKey = AssemblyKeyBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(OpenAiKeyBox.Text)) settings.OpenAiApiKey = OpenAiKeyBox.Text.Trim();
        settings.Save();
        AssemblyKeyBox.Text = string.Empty;
        OpenAiKeyBox.Text = string.Empty;
        UpdateSettingsPanel();
        ProviderText.Text = "Keys saved · native Fedora recorder";
        ProcessingText.Text = "API keys saved. Start a recording when you are ready.";
    }

    private void Refresh_Click(object? sender, RoutedEventArgs e) => _ = LoadMeetingsAsync();

    private void MeetingsList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var index = MeetingsList.SelectedIndex;
        if (index < 0 || index >= _meetings.Count) return;
        SelectMeeting(_meetings[index]);
    }

    private void SelectMeeting(Meeting meeting)
    {
        _selectedMeeting = meeting;
        meeting.EnsureCollections();
        DetailTitleText.Text = meeting.Title;
        DetailMetaText.Text = $"{meeting.DateLabel} · {meeting.DurationLabel} · {meeting.StatusLabel}";
        RetryButton.IsVisible = meeting.ProcessingPhase == ProcessingPhase.Failed && meeting.HasAudio;
        SummaryText.Text = string.IsNullOrWhiteSpace(meeting.Summary.Overview)
            ? string.IsNullOrWhiteSpace(meeting.ProcessingError)
                ? "The meeting summary will appear here."
                : meeting.ProcessingError
            : meeting.Summary.Overview;

        ActionItemsList.ItemsSource = meeting.Summary.ActionItems.Count == 0
            ? [new TextBlock { Text = "No action items yet.", Foreground = Avalonia.Media.Brushes.Gray }]
            : meeting.Summary.ActionItems.Select(item => new TextBlock
            {
                Text = $"• {item.Text}" + (string.IsNullOrWhiteSpace(item.Owner) ? string.Empty : $" — {item.Owner}"),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                Margin = new Avalonia.Thickness(0, 0, 0, 6)
            }).Cast<Control>().ToList();

        TranscriptList.ItemsSource = meeting.Transcript.Count == 0
            ? [new TextBlock { Text = "Transcript segments will appear after processing.", Foreground = Avalonia.Media.Brushes.Gray }]
            : meeting.Transcript.Select(segment => new StackPanel
            {
                Margin = new Avalonia.Thickness(0, 0, 0, 12),
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{segment.Timestamp} · {segment.SpeakerName}",
                        FontWeight = Avalonia.Media.FontWeight.SemiBold,
                        Foreground = Avalonia.Media.Brushes.DarkSlateGray
                    },
                    new TextBlock
                    {
                        Text = segment.Text,
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    }
                }
            }).Cast<Control>().ToList();
    }

    private void RebuildMeetingRows()
    {
        var selectedId = _selectedMeeting?.Id;
        _meetingRows.Clear();
        foreach (var meeting in _meetings)
        {
            meeting.EnsureCollections();
            _meetingRows.Add($"{meeting.Title}\n{meeting.DateLabel} · {meeting.DurationLabel} · {meeting.StatusLabel}");
        }

        if (selectedId is not null)
        {
            var index = _meetings.FindIndex(meeting => meeting.Id == selectedId);
            if (index >= 0) MeetingsList.SelectedIndex = index;
        }
    }

    private async Task SaveMeetingsAsync()
    {
        foreach (var meeting in _meetings) meeting.EnsureCollections();
        await _repository.SaveAsync(_meetings);
    }

    private void UpdateRecordingClock()
    {
        if (!_capture.IsCapturing) return;
        var elapsed = _capture.Elapsed;
        TimerText.Text = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss")
            : elapsed.ToString(@"mm\:ss");
    }

    private void UpdateSettingsPanel()
    {
        var settings = LinuxSettings.Current;
        var missingAssembly = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEETING_ASSISTANT_ASSEMBLYAI_API_KEY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASSEMBLYAI_API_KEY"))
            && string.IsNullOrWhiteSpace(settings.AssemblyAiApiKey);
        var missingOpenAi = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEETING_ASSISTANT_OPENAI_API_KEY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY"))
            && string.IsNullOrWhiteSpace(settings.OpenAiApiKey);
        SettingsPanel.IsVisible = missingAssembly || missingOpenAi;
    }
}

internal static class MeetingCompletionCopy
{
    public static void CopyCompletionState(this Meeting target, Meeting source)
    {
        target.Title = source.Title;
        target.Status = source.Status;
        target.ProcessingPhase = source.ProcessingPhase;
        target.ProcessingError = source.ProcessingError;
        target.TranscriptionProvider = source.TranscriptionProvider;
        target.TranscriptionModel = source.TranscriptionModel;
        target.TranscriptionJobId = source.TranscriptionJobId;
        target.DetectedLanguage = source.DetectedLanguage;
        target.TranscriptText = source.TranscriptText;
        target.TranscribedAt = source.TranscribedAt;
        target.SummarizedAt = source.SummarizedAt;
        target.ProcessedAt = source.ProcessedAt;
        target.AudioDurationMs = source.AudioDurationMs;
        target.TranscriptionDurationMs = source.TranscriptionDurationMs;
        target.SummaryDurationMs = source.SummaryDurationMs;
        target.ParticipantCount = source.ParticipantCount;
        target.Speakers = source.Speakers;
        target.Transcript = source.Transcript;
        target.Summary = source.Summary;
        target.UpdatedAt = DateTimeOffset.Now;
    }
}
