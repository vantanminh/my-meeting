# Meeting Assistant for Windows

Native C# / WPF desktop experience for recording a meeting locally, identifying speaker turns, and turning the conversation into a transcript, summary, decisions, deadlines, and action items.

## Run it

Requirements: Windows 10/11 and the .NET 8 SDK. The project uses WASAPI through NAudio for microphone and Windows system-audio loopback. If Windows cannot open an endpoint, the app automatically switches to a visible preview fallback so the flow remains recoverable.

```powershell
dotnet restore MeetingAssistant.sln
dotnet build MeetingAssistant.sln --configuration Release
dotnet run --project src/MeetingAssistant/MeetingAssistant.csproj
```

The first screen supports email/password auth and a local workspace. Local workspace mode is intentionally available for offline use; it stores meetings under `%LOCALAPPDATA%\MeetingAssistant`. No meeting bot joins a call.

## Product flow included

- Auth shell with sign-in, sign-up, validation, and offline access.
- Meetings hub with search across titles, speakers, and transcript text.
- Recording setup for microphone, system audio, quality, local-copy retention, and device test.
- Active recording with elapsed timer, tray status, mic/system level feedback, active-speaker signal, pause/resume/stop controls, and `Ctrl + Shift + R` global hotkey.
- Processing state with transcription, speaker recognition, analysis, progress, a detail line and elapsed clock, retry, and recovery states. Closing the window while processing keeps it running in the tray.
- Tray icon with a quick-status flyout: recording timer, processing stage, and one-click stop, cancel, retry, open, or exit.
- Display size from 80% to 150% (Ctrl + plus, Ctrl + minus, Ctrl + 0, Ctrl + mouse wheel).
- Keyboard shortcuts: Ctrl + F search meetings (Esc clears), Ctrl + N new recording, Ctrl + S save the open meeting.
- Meeting review with editable transcript, speaker filtering, summary, key points, decisions, action items, deadlines, questions, speaker renaming, and questions answered from that meeting.
- Click a transcript line to play that moment from the local recording, then click it again to replay. While audio plays, the subtitle and the highlighted line follow the file.
- Speaker profile management and settings for capture sources, retention, sync pause, shortcut state, and startup preference.
- Responsive native window: Windows 11 chrome with rounded corners, a Mica-style backdrop, caption buttons, and a status bar. Dark mode is a warm ink canvas and light mode is warm paper, with jade as the accent. The sidebar collapses to an icon rail, dense two-column screens reflow into one column, content stays centered up to 1120px, and every workspace view remains vertically scrollable down to the 760×560 minimum window size.

## Architecture

The UI depends on small service contracts for auth, meeting persistence, audio capture, meeting intelligence, cloud sync, global hotkey, and tray state. The current build includes local adapters so it is useful without credentials:

- `WindowsAudioCaptureService` captures separate WAV tracks with WASAPI, fully closes both writers before processing starts, and falls back to `DemoAudioCaptureService` when device access is unavailable.
- `JsonMeetingRepository` is atomic local JSON persistence with starter meetings for a new workspace.
- `DemoMeetingIntelligenceService` provides deterministic local processing so every UI state can be exercised.
- `LocalAuthService` and `LocalCloudSyncService` provide offline-first behavior. The included Firebase Auth/Firestore adapters activate from package-time configuration without changing the view model or screens.
- Firebase sync restores the signed-in user's meetings at startup, writes new meetings and edits to `users/{uid}/meetings/{meetingId}`, and keeps the local JSON cache as the recovery path when the network is unavailable.

To turn on the included Firebase REST adapters for a local run, set the public Firebase Web API key and project id in the process environment (never commit them to source):

```powershell
$env:MEETING_ASSISTANT_FIREBASE_API_KEY = "your-web-api-key"
$env:MEETING_ASSISTANT_FIREBASE_PROJECT_ID = "your-project-id"
dotnet run --project src/MeetingAssistant/MeetingAssistant.csproj
```

Without both values, the app intentionally stays in local mode and offers the offline workspace.

Before sharing a Firebase-backed build, enable Email/Password under Firebase Authentication, create the Firestore database, and deploy the user-scoped rules from the repository after selecting the intended project:

```powershell
$env:MEETING_ASSISTANT_FIREBASE_PROJECT_ID = "your-project-id"
.\firebase\deploy-rules.ps1
```

The rules allow an authenticated user to read and write only `users/{uid}/meetings/*`.

## Speech-to-text and meeting notes

After a recording stops, the app transcribes the finished audio once, then asks OpenAI for structured meeting notes. The same meeting record is updated in place. A retry after a summary failure reuses the saved transcript and does not submit another transcription job. A meeting that already completed is not processed again.

AssemblyAI is the default transcription provider. It uploads the mixed microphone and system-audio WAV from the app, with `speaker_labels` enabled, and polls the pre-recorded transcript API. Speech models follow the current AssemblyAI default, `universal-3-5-pro` with `universal-2` as the language fallback. Vietnamese meetings keep English technical terms: when the meeting language is `vi`, detection is steered to Vietnamese and English code switching instead of translating those terms. `auto` uses AssemblyAI language detection. Speaker labels such as `A` are shown as `Speaker A` with utterance timestamps.

OpenAI writes the notes through the Responses API and structured outputs. The default summary model is `gpt-6-luna`. The whole transcript is sent when it fits the model context. Longer transcripts are split into time-ordered parts, extracted as structured facts, then merged. The model is instructed not to invent decisions, owners, deadlines, or real names.

Keys stay on this machine. The Settings page can save them to the current Windows user environment. The app also reads process environment variables. The scoped key wins when both are set:

```text
ASSEMBLYAI_API_KEY
MEETING_ASSISTANT_ASSEMBLYAI_API_KEY
MEETING_TRANSCRIPTION_PROVIDER
MEETING_ASSISTANT_TRANSCRIPTION_PROVIDER
MEETING_ASSISTANT_ASSEMBLYAI_SPEECH_MODELS
OPENAI_API_KEY
MEETING_ASSISTANT_OPENAI_API_KEY
MEETING_SUMMARY_MODEL
MEETING_ASSISTANT_OPENAI_SUMMARY_MODEL
MEETING_ASSISTANT_OPENAI_TRANSCRIPTION_MODEL
MEETING_ASSISTANT_OPENAI_TRANSCRIPTION_LANGUAGE
```

`MEETING_TRANSCRIPTION_PROVIDER=openai` keeps the previous OpenAI file-transcription path. A real WASAPI recording is reopened and converted to provider-compatible mono 16 kHz PCM16 WAV files before upload. Empty loopback tracks are skipped when another track is valid. The original local recording remains available when processing fails, so `Retry` never loses the capture.

Processing runs in the background after Stop. The meeting row is saved before transcription starts, and Record stays available for the next meeting. If the app closes mid-processing, the next launch marks that meeting as needing retry and keeps any transcript already saved. Use **Scan recordings** on the meetings list to bring back a WAV folder that never received a meeting row. Open the recovered meeting and choose Retry.

For a development run, the minimum setup is:

```powershell
$env:ASSEMBLYAI_API_KEY = "your-assemblyai-api-key"
$env:OPENAI_API_KEY = "your-openai-api-key"
$env:MEETING_SUMMARY_MODEL = "gpt-6-luna"
dotnet run --project src/MeetingAssistant/MeetingAssistant.csproj
```

Never put an OpenAI key in source control or in the shareable installer. Each person should use a separate key or project key and set spending limits.

## Build a shareable installer

The installer is self-contained, so another Windows machine does not need the .NET runtime. Firebase's Web API key and project id are written into `firebase.config.json` inside the package at build time. They are public Firebase client configuration values, but should still be supplied through environment variables rather than committed:

```powershell
$env:MEETING_ASSISTANT_FIREBASE_API_KEY = "your-web-api-key"
$env:MEETING_ASSISTANT_FIREBASE_PROJECT_ID = "your-project-id"
.\installer\build-installer.ps1
```

Install Inno Setup first if the script reports that `ISCC.exe` is missing:

```powershell
winget install --id JRSoftware.InnoSetup -e
```

The generated installer is `dist\MeetingAssistant-Setup.exe`. Do not put an OpenAI API key in this installer; each user sets their own key from Settings.

## Fedora package

Each GitHub release also publishes a Fedora RPM named like `meeting-assistant-<version>-1.fcXX.x86_64.rpm`. On Fedora x86_64, install it with:

```bash
sudo dnf install ./meeting-assistant-<version>-1.fcXX.x86_64.rpm
```

The package installs a native Avalonia/.NET Linux application, a `Meeting Assistant` desktop entry, and the `meeting-assistant` command; Wine is not used. It records the default microphone and default output monitor through `parecord`, which works with Fedora's PipeWire/PulseAudio session. AssemblyAI and OpenAI keys are entered in the app's setup card and stored in the current user's local settings file.

The first Linux shell focuses on the core record → transcribe → summarize → local library workflow. Windows-specific tray controls, global hotkeys, automatic updates, live audio meters, and device selection are not ported yet. Linux upload preparation uses Fedora's `ffmpeg-free` package to produce the same compact MP3 format as Windows; portable WAV remains the fallback if encoding is unavailable.

## GitHub update channel and CI/CD release

The app checks a public GitHub repository for its latest non-prerelease release when a workspace opens and periodically in the background. When a newer release contains `MeetingAssistant-Setup.exe`, the app waits until it is idle, downloads the package with byte-level progress, and shows a dedicated in-app update surface for downloading, installing, and restarting. The installer runs silently and relaunches Meeting Assistant automatically, so the user never has to step through an installer wizard. Network checks are bounded by a short timeout so an unavailable GitHub does not block the UI.

The workflow at `.github/workflows/release.yml` runs on every push to `main` or `master` (and can be started manually). It finds the highest existing `vMAJOR.MINOR.PATCH` tag, increments the patch number, embeds that version into the executable and installer, builds the self-contained Windows `.exe` and native Fedora `.rpm`, and publishes both as GitHub Release assets. Version numbers are therefore advanced by release tags and do not require a source-code version commit or a CI loop.

Before enabling the workflow:

1. Make the GitHub repository **Public**. The installed app uses GitHub's unauthenticated latest-release endpoint.
2. In **Settings → Secrets and variables → Actions → Variables**, add `MEETING_ASSISTANT_FIREBASE_API_KEY` and `MEETING_ASSISTANT_FIREBASE_PROJECT_ID`. The API key is the Firebase Web API key; it is not an OpenAI key.
3. Ensure Actions can write repository contents. The workflow requests `contents: write` and uses the automatically provided `GITHUB_TOKEN`; no GitHub personal access token is packaged into the app.

The release build injects the GitHub owner and repository name automatically from the workflow context. Local builds default to `vantanminh/my-meeting`; override them when building a fork:

```powershell
$env:MEETING_ASSISTANT_GITHUB_OWNER = "your-github-owner"       # optional for this repository
$env:MEETING_ASSISTANT_GITHUB_REPOSITORY = "your-public-repository" # optional for this repository
$env:MEETING_ASSISTANT_APP_VERSION = "1.0.0"
.\installer\build-installer.ps1
```

The first CI run creates `v1.0.0`; later runs create `v1.0.1`, `v1.0.2`, and so on. A package built from source remains usable and uses the default public repository unless its update channel is explicitly disabled.

## Verification

Run the deterministic smoke checks:

```powershell
dotnet run --project tests/MeetingAssistant.Smoke/MeetingAssistant.Smoke.csproj --configuration Release
```

The smoke project checks initial auth state, both audio setup sources, WASAPI/fallback capture and finalized WAV files, processing progress, transcript speaker turns, speaker profiles, PCM16 OpenAI audio normalization and malformed-audio recovery, summary action items, GitHub release parsing/downloads, and bounded update timeouts.
