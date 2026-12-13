using System.Diagnostics;
using MeetingAssistant.Models;

namespace MeetingAssistant.Services;

/// <summary>
/// Captures microphone and output-monitor audio through pipewire-pulse/PulseAudio's command-line tools.
/// Fedora desktops normally provide this through pipewire-pulseaudio plus pulseaudio-utils.
/// </summary>
public sealed class PulseAudioCaptureService : IAudioCaptureService
{
    private readonly object _gate = new();
    private Process? _microphoneProcess;
    private Process? _systemProcess;
    private AudioConfiguration _configuration = new();
    private string? _sessionDirectory;
    private string? _microphonePath;
    private string? _systemAudioPath;
    private DateTimeOffset _startedAt;
    private readonly Stopwatch _elapsed = new();
    private bool _disposed;

    public string CaptureProvider => "PipeWire/PulseAudio";
    public bool IsCapturing { get; private set; }
    public bool IsPaused { get; private set; }
    public TimeSpan Elapsed => _elapsed.Elapsed;
    public event EventHandler<AudioLevelsEventArgs>? LevelsChanged;

    public Task StartAsync(AudioConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (IsCapturing) throw new InvalidOperationException("Recording is already active.");
            EnsureRecorderAvailable();

            _configuration = configuration;
            _sessionDirectory = Path.Combine(
                AppPaths.RecordingsDirectory,
                $"{DateTime.Now:yyyy-MM-dd-HHmmss}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_sessionDirectory);
            SetUserOnlyDirectory(_sessionDirectory);
            _microphonePath = Path.Combine(_sessionDirectory, "microphone.wav");
            _systemAudioPath = Path.Combine(_sessionDirectory, "system-audio.wav");
            _startedAt = DateTimeOffset.Now;

            var microphoneArguments = BuildArguments(configuration.MicrophoneId, _microphonePath, systemMonitor: false);
            var systemArguments = BuildArguments(configuration.SystemAudioId, _systemAudioPath, systemMonitor: true);
            Process? microphone = null;
            Process? system = null;
            try
            {
                microphone = StartRecorder(microphoneArguments);
                system = StartRecorder(systemArguments);
                Thread.Sleep(700);

                var microphoneError = microphone.HasExited ? ReadProcessError(microphone) : null;
                var systemError = system.HasExited ? ReadProcessError(system) : null;
                if (microphone.HasExited || system.HasExited)
                {
                    var detail = string.Join(" ", new[] { microphoneError, systemError }.Where(error => !string.IsNullOrWhiteSpace(error)));
                    throw new InvalidOperationException(
                        "Could not start both microphone and system-audio capture. Install pulseaudio-utils, make sure a desktop audio session is running, and check microphone permissions. " + detail);
                }

                _microphoneProcess = microphone;
                _systemProcess = system;
                _elapsed.Restart();
                IsCapturing = true;
                IsPaused = false;
                LevelsChanged?.Invoke(this, new AudioLevelsEventArgs(0.2, 0.2, "Recording"));
                return Task.CompletedTask;
            }
            catch
            {
                TerminateImmediately(microphone);
                TerminateImmediately(system);
                TryDeleteDirectory(_sessionDirectory);
                throw;
            }
        }
    }

    public Task PauseAsync()
    {
        lock (_gate)
        {
            if (!IsCapturing || IsPaused) return Task.CompletedTask;
            SendSignal(_microphoneProcess, "STOP");
            SendSignal(_systemProcess, "STOP");
            _elapsed.Stop();
            IsPaused = true;
            LevelsChanged?.Invoke(this, new AudioLevelsEventArgs(0, 0, "Paused"));
            return Task.CompletedTask;
        }
    }

    public Task ResumeAsync()
    {
        lock (_gate)
        {
            if (!IsCapturing || !IsPaused) return Task.CompletedTask;
            SendSignal(_microphoneProcess, "CONT");
            SendSignal(_systemProcess, "CONT");
            _elapsed.Start();
            IsPaused = false;
            LevelsChanged?.Invoke(this, new AudioLevelsEventArgs(0.2, 0.2, "Recording"));
            return Task.CompletedTask;
        }
    }

    public async Task<RecordingData> StopAsync()
    {
        Process? microphone;
        Process? system;
        string? sessionDirectory;
        string? microphonePath;
        string? systemAudioPath;
        AudioConfiguration configuration;
        DateTimeOffset startedAt;
        TimeSpan duration;

        lock (_gate)
        {
            if (!IsCapturing)
                throw new InvalidOperationException("Recording is not active.");
            microphone = _microphoneProcess;
            system = _systemProcess;
            sessionDirectory = _sessionDirectory;
            microphonePath = ExistingFile(_microphonePath);
            systemAudioPath = ExistingFile(_systemAudioPath);
            configuration = _configuration;
            startedAt = _startedAt;
            if (IsPaused)
            {
                SendSignal(microphone, "CONT");
                SendSignal(system, "CONT");
            }
            _elapsed.Stop();
            duration = _elapsed.Elapsed;
        }

        await StopRecorder(microphone);
        await StopRecorder(system);

        lock (_gate)
        {
            IsCapturing = false;
            IsPaused = false;
            _microphoneProcess = null;
            _systemProcess = null;
            _elapsed.Reset();
        }

        microphonePath = ExistingFile(microphonePath);
        systemAudioPath = ExistingFile(systemAudioPath);
        if (microphonePath is null && systemAudioPath is null)
            throw new InvalidOperationException("The audio recorder did not produce a readable WAV file.");

        LevelsChanged?.Invoke(this, new AudioLevelsEventArgs(0, 0, "Stopped"));
        return new RecordingData
        {
            Title = configuration.Title,
            StartedAt = startedAt,
            Duration = duration,
            Configuration = configuration,
            MicrophonePath = microphonePath,
            SystemAudioPath = systemAudioPath,
            SessionDirectory = sessionDirectory
        };
    }

    public async Task<DeviceTestResult> TestAsync(AudioConfiguration configuration, CancellationToken cancellationToken = default)
    {
        try
        {
            EnsureRecorderAvailable();
            var testDirectory = Path.Combine(Path.GetTempPath(), $"meeting-audio-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(testDirectory);
            var path = Path.Combine(testDirectory, "test.wav");
            using var process = StartRecorder(BuildArguments(configuration.MicrophoneId, path, systemMonitor: false));
            await Task.Delay(1200, cancellationToken);
            if (process.HasExited)
            {
                var error = ReadProcessError(process);
                TryDeleteDirectory(testDirectory);
                return new DeviceTestResult(false, "The microphone source is not available. " + error, 0, 0);
            }

            await StopRecorder(process);
            var success = File.Exists(path) && new FileInfo(path).Length > 1024;
            TryDeleteDirectory(testDirectory);
            return success
                ? new DeviceTestResult(true, "PipeWire/PulseAudio capture is available.", 0.35, 0)
                : new DeviceTestResult(false, "The recorder started but did not produce audio.", 0, 0);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new DeviceTestResult(false, exception.Message, 0, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        TerminateImmediately(_microphoneProcess);
        TerminateImmediately(_systemProcess);
    }

    private static string BuildArguments(string? device, string outputPath, bool systemMonitor)
    {
        var selected = !string.IsNullOrWhiteSpace(device) && device != "default"
            ? device!
            : systemMonitor ? "@DEFAULT_MONITOR@" : null;
        var deviceArgument = selected is null ? string.Empty : $" --device={Quote(selected)}";
        return $"--file-format=wav --rate=48000 --channels=2{deviceArgument} {Quote(outputPath)}";
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static Process StartRecorder(string arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            Arguments = "-c " + Quote("exec parecord " + arguments),
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start parecord.");
    }

    private static async Task StopRecorder(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                SendSignal(process, "INT");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
            }
        }
        finally
        {
            process.Dispose();
        }
    }

    private static void TerminateImmediately(Process? process)
    {
        try
        {
            if (process is not null && !process.HasExited) process.Kill(entireProcessTree: true);
            process?.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void SendSignal(Process? process, string signal)
    {
        if (process is null || process.HasExited) return;
        try
        {
            using var kill = Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/kill",
                Arguments = $"-{signal} {process.Id}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            kill?.WaitForExit(1000);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string? ReadProcessError(Process process)
    {
        try
        {
            var stderr = process.StandardError.ReadToEnd().Trim();
            return string.IsNullOrWhiteSpace(stderr) ? null : stderr.Split('\n').LastOrDefault();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void EnsureRecorderAvailable()
    {
        if (!File.Exists("/usr/bin/parecord") && !File.Exists("/usr/sbin/parecord") && !File.Exists("/bin/parecord"))
        {
            throw new InvalidOperationException(
                "parecord was not found. Install Fedora's pulseaudio-utils package; PipeWire desktops normally already provide the audio server.");
        }
    }

    private static void SetUserOnlyDirectory(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string? ExistingFile(string? path)
        => !string.IsNullOrWhiteSpace(path) && File.Exists(path) && new FileInfo(path).Length > 44 ? path : null;

    private static void TryDeleteDirectory(string? directory)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
