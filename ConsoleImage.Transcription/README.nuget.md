# ConsoleImage.Transcription

Whisper-based audio transcription for ConsoleImage. Auto-generates subtitles from video/audio files using OpenAI Whisper
models.

## Features

- **Whisper.NET integration** - Local speech-to-text using OpenAI Whisper models
- **Auto model download** - Downloads Whisper models on first use
- **Multiple formats** - Outputs SRT or VTT subtitle files
- **Speaker diarization** - Distinguishes different speakers with color coding
- **Time-limited transcription** - Process specific portions of audio
- **Cross-platform** - Windows, Linux, macOS support

## Installation

```bash
# Install the transcription library
dotnet add package mostlylucid.consoleimage.transcription
```

## Usage

```csharp
using ConsoleImage.Transcription;

using var whisper = new WhisperTranscriptionService()
    .WithModel("base")
    .WithLanguage("en");

var result = await whisper.TranscribeFileAsync("video.mp4");
await VttFormatter.WriteAsync("video.vtt", result.Segments);
```

## CLI Usage

When used with the `consoleimage` CLI:

```bash
# Auto-transcribe video with Whisper
consoleimage movie.mp4 --subs whisper

# Specify model size
consoleimage movie.mp4 --subs whisper --whisper-model small

# Transcribe specific time range
consoleimage movie.mp4 --subs whisper -ss 60 -t 30

# YouTube with auto-transcription
consoleimage "https://youtu.be/VIDEO_ID" --subs whisper
```

## Model Sizes

| Model  | VRAM  | Speed   | Accuracy |
|--------|-------|---------|----------|
| tiny   | ~1GB  | Fast    | Basic    |
| base   | ~1GB  | Fast    | Good     |
| small  | ~2GB  | Medium  | Better   |
| medium | ~5GB  | Slow    | Great    |
| large  | ~10GB | Slowest | Best     |

Models are downloaded automatically on first use.

## Requirements

- .NET 11.0+
- Whisper.net CPU runtime (downloaded on demand or supplied by the host application)
- Whisper.net for 16 kHz PCM WAV input and FFmpeg for other audio formats

## License

Unlicense - Public Domain
