using System.Diagnostics;
using ConsoleImage.Core;
using ConsoleImage.Core.Subtitles;
using ConsoleImage.Cli.Utilities;
using ConsoleImage.Transcription;
using ConsoleImage.Video.Core;

namespace ConsoleImage.Cli.Handlers;

/// <summary>
///     Handles transcription operations - generates VTT/SRT from video/audio.
///     Usage: consoleimage transcribe input.mp4 -o output.vtt
///     consoleimage input.mp4 --transcript (streams to stdout)
/// </summary>
public static class TranscriptionHandler
{
    public static async Task<int> HandleAsync(TranscriptionOptions opts, CancellationToken ct)
    {
        // Determine output path - default to VTT
        var outputPath = opts.OutputPath;
        if (string.IsNullOrEmpty(outputPath))
        {
            if (IsUrl(opts.InputPath))
            {
                // For URLs, use a sensible local filename
                var videoId = System.Text.RegularExpressions.Regex.Match(opts.InputPath,
                    @"[?&]v=([a-zA-Z0-9_-]{11})|youtu\.be/([a-zA-Z0-9_-]{11})|/shorts/([a-zA-Z0-9_-]{11})");
                var id = videoId.Groups.Cast<System.Text.RegularExpressions.Group>()
                    .Skip(1).FirstOrDefault(g => g.Success)?.Value ?? "transcript";
                outputPath = $"{id}.vtt";
            }
            else
            {
                outputPath = Path.ChangeExtension(opts.InputPath, ".vtt");
            }
        }

        if (!opts.Force && (opts.CachedTrack ?? await TranscriptCache.ReadAsync(opts.CachePath, ct)) is { } cached)
        {
            if (!opts.Quiet) Console.Error.WriteLine($"Using cached transcription: {cached.SourceFile}");
            var segments = TranscriptCache.Segments(cached).ToList();
            if (opts.StreamToStdout)
                foreach (var seg in segments)
                    Console.WriteLine($"[{FormatTime(seg.StartTime)} --> {FormatTime(seg.EndTime)}] {seg.Text.Trim()}");
            if (outputPath.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
                await VttFormatter.WriteAsync(outputPath, segments, opts.Diarize, ct);
            else
                await SrtFormatter.WriteAsync(outputPath, segments, opts.Diarize, ct);
            return 0;
        }
        return await GenerateSubtitlesAsync(opts, outputPath, ct);
    }

    private static async Task<int> GenerateSubtitlesAsync(
        TranscriptionOptions opts,
        string outputPath,
        CancellationToken ct)
    {
        var isVtt = outputPath.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase);
        var quiet = opts.Quiet || opts.StreamToStdout;

        if (!quiet)
        {
            Console.Error.WriteLine($"Transcribing: {opts.InputPath}");
            Console.Error.WriteLine($"Model: {opts.ModelSize}, Language: {opts.Language}");
            Console.Error.WriteLine($"Output: {outputPath} ({(isVtt ? "WebVTT" : "SRT")})");
            if (opts.Diarize)
                Console.Error.WriteLine("Diarization: enabled");
            Console.Error.WriteLine();
        }

        // Initialize whisper service
        var whisper = new WhisperTranscriptionService()
            .WithModel(opts.ModelSize)
            .WithLanguage(opts.Language);

        if (opts.Threads.HasValue) whisper.WithThreads(opts.Threads.Value);

        // Progress for model download (always show on stderr)
        var downloadProgress = new Progress<(long downloaded, long total, string status)>(p =>
        {
            if (p.total > 0)
            {
                var pct = (int)(p.downloaded * 100 / p.total);
                Console.Error.Write($"\r{p.status} ({pct}%)          ");
            }
            else
            {
                Console.Error.Write($"\r{p.status}          ");
            }
        });

        var transcribeProgress = new Progress<(int segments, double seconds, string status)>(p =>
        {
            if (!quiet)
                Console.Error.Write(
                    $"\rSegments: {p.segments} | Time: {p.seconds:F1}s | {TruncateText(p.status, 40)}          ");
        });

        try
        {
            // Pre-initialize whisper (download model if needed)
            if (!quiet)
                Console.Error.WriteLine("Initializing Whisper...");
            await whisper.InitializeAsync(downloadProgress, ct);
            if (!quiet)
                Console.Error.WriteLine();

            // Normalize every input through the resolved FFmpeg, including standalone audio.
            var audioPath = Path.Combine(Path.GetTempPath(), $"consoleimage_audio_{Guid.NewGuid():N}.wav");
            try
            {
                if (!quiet)
                    Console.Error.WriteLine("Resolving FFmpeg...");

                // Resolve FFmpeg via FFmpegProvider (searches PATH, WinGet, cache, auto-downloads)
                var ffmpegPath = opts.FfmpegPath;
                if (string.IsNullOrEmpty(ffmpegPath))
                {
                    try
                    {
                        ffmpegPath = await FFmpegProvider.GetFFmpegPathAsync(null, null, ct);
                    }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"FFmpeg is required for transcription but could not be found: {ex.Message}\n" +
                            "  Windows: winget install FFmpeg\n" +
                            "  macOS:   brew install ffmpeg\n" +
                            "  Linux:   apt install ffmpeg");
                    }
                }

                // For YouTube URLs, resolve to a direct stream URL via yt-dlp
                var ffmpegInputPath = opts.InputPath;
                if (YtdlpProvider.IsYouTubeUrl(opts.InputPath))
                {
                    if (!quiet)
                        Console.Error.WriteLine("Resolving YouTube URL via yt-dlp...");

                    var ytdlpPath = await YtdlpProvider.GetYtdlpPathAsync(ct: ct);
                    var streamInfo = await YtdlpProvider.GetStreamInfoAsync(opts.InputPath, ytdlpPath, ct: ct);
                    if (streamInfo == null)
                        throw new InvalidOperationException(
                            "Failed to resolve YouTube URL. Check the URL is valid and yt-dlp is working.");

                    // Use the audio URL if separate, otherwise the video URL contains audio
                    ffmpegInputPath = streamInfo.AudioUrl ?? streamInfo.VideoUrl;

                    if (!quiet)
                        Console.Error.WriteLine($"Resolved: {streamInfo.Title}");
                }

                if (!quiet)
                    Console.Error.WriteLine("Extracting audio...");
                await ExtractAudioAsync(ffmpegInputPath, audioPath, opts.StartTime, opts.Duration,
                    opts.EnhanceAudio, ffmpegPath, ct);
                if (!quiet)
                    Console.Error.WriteLine("Audio extracted.");

                // Streaming progress handler that outputs text as it's transcribed
                var streamingProgress = new Progress<(int segments, double seconds, string status)>(p =>
                {
                    if (!quiet)
                        Console.Error.Write(
                            $"\rSegments: {p.segments} | Time: {p.seconds:F1}s | {TruncateText(p.status, 40)}          ");
                });

                // Transcribe
                var result = await whisper.TranscribeFileAsync(audioPath, streamingProgress, ct);

                if (result.Segments.Count == 0)
                    Console.Error.WriteLine("Whisper detected no speech in the selected range. Try a longer range or a larger model.");

                if (result.Segments.Count > 0)
                    await TranscriptCache.SaveAsync(opts.CachePath, result.Segments, opts.Diarize, ct);

                // Stream output to stdout if requested
                if (opts.StreamToStdout)
                    foreach (var seg in result.Segments)
                    {
                        // Output format: [timestamp] text
                        var startTime = FormatTime(seg.StartTime);
                        var endTime = FormatTime(seg.EndTime);
                        Console.WriteLine($"[{startTime} --> {endTime}] {seg.Text.Trim()}");
                    }

                if (!quiet)
                {
                    Console.Error.WriteLine();
                    Console.Error.WriteLine(
                        $"Transcription complete: {result.Segments.Count} segments in {result.ProcessingTimeMs}ms");
                    Console.Error.WriteLine($"Audio duration: {result.AudioDurationSeconds:F1}s");
                    Console.Error.WriteLine(
                        $"Speed: {result.AudioDurationSeconds / (result.ProcessingTimeMs / 1000.0):F1}x realtime");
                }

                // Write output file (VTT or SRT)
                if (isVtt)
                    await VttFormatter.WriteAsync(outputPath, result.Segments, opts.Diarize, ct);
                else
                    await SrtFormatter.WriteAsync(outputPath, result.Segments, opts.Diarize, ct);

                if (!quiet)
                    Console.Error.WriteLine($"Saved: {outputPath}");

                return 0;
            }
            finally
            {
                // Cleanup temp audio
                if (File.Exists(audioPath))
                    try
                    {
                        File.Delete(audioPath);
                    }
                    catch
                    {
                    }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"\nTranscription failed: {ex.Message}");
            if (ex.InnerException != null) Console.Error.WriteLine($"  Inner: {ex.InnerException.Message}");
            // Debug: show full exception type
            Console.Error.WriteLine($"  Exception type: {ex.GetType().FullName}");
            return 1;
        }
        finally
        {
            whisper.Dispose();
        }
    }

    private static string FormatTime(TimeSpan ts)
    {
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
    }

    private static bool IsUrl(string path)
    {
        return path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ExtractAudioAsync(string inputPath, string audioPath, double? startTime, double? duration,
        bool enhanceAudio, string? resolvedFfmpegPath, CancellationToken ct)
    {
        // Use pre-resolved FFmpeg path (from FFmpegProvider)
        var ffmpegPath = resolvedFfmpegPath;
        if (string.IsNullOrEmpty(ffmpegPath))
            throw new InvalidOperationException(
                "FFmpeg not found. Install FFmpeg or ensure it is on your PATH.\n" +
                "  Windows: winget install FFmpeg\n" +
                "  macOS:   brew install ffmpeg\n" +
                "  Linux:   apt install ffmpeg");

        // Build FFmpeg arguments - handle URLs with proper quoting
        // For URLs, we need to handle special characters and add timeout/reconnect options
        var isUrl = IsUrl(inputPath);
        var inputArg = isUrl
            ? $"-reconnect 1 -reconnect_streamed 1 -reconnect_delay_max 5 -i \"{inputPath}\""
            : $"-i \"{inputPath}\"";

        // Add time range options if specified
        var timeArgs = "";
        if (startTime.HasValue)
            timeArgs += $"-ss {startTime.Value:F2} ";
        if (duration.HasValue)
            timeArgs += $"-t {duration.Value:F2} ";

        // Speech-optimized audio filters for better Whisper recognition:
        // highpass=f=200    - Remove low-freq rumble/hum below 200Hz
        // lowpass=f=3000    - Remove high-freq noise above 3kHz (speech is 300-3000Hz)
        // NOTE: loudnorm and afftdn removed  -  loudnorm requires two-pass (slow),
        // afftdn distorts clean audio. These simple filters are fast and safe.
        var audioFilter = enhanceAudio
            ? "-af \"highpass=f=200,lowpass=f=3000\" "
            : "";

        // Extract audio: 16kHz mono WAV (required for Whisper)
        var args = $"{timeArgs}{inputArg} -vn {audioFilter}-ar 16000 -ac 1 -acodec pcm_s16le -y \"{audioPath}\"";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        if (process == null)
            throw new InvalidOperationException("Failed to start FFmpeg");

        // Read stderr in background (FFmpeg writes progress here)
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        // Wait with timeout for URL sources (they can hang)
        var timeout = isUrl ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(30);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            process.Kill(true);
            throw new TimeoutException($"FFmpeg audio extraction timed out after {timeout.TotalMinutes} minutes");
        }

        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            // Extract just the error message, not the full FFmpeg banner
            var errorLines = stderr.Split('\n')
                .Where(l => l.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("Invalid", StringComparison.OrdinalIgnoreCase) ||
                            l.Contains("failed", StringComparison.OrdinalIgnoreCase))
                .Take(3);
            var errorMsg = string.Join("\n", errorLines);
            if (string.IsNullOrEmpty(errorMsg))
                errorMsg = "Unknown error (check FFmpeg output)";
            if (isUrl) errorMsg = errorMsg.Replace(inputPath, "[stream URL]", StringComparison.Ordinal);
            throw new InvalidOperationException($"FFmpeg failed: {errorMsg}");
        }

        // Verify output file exists
        if (!File.Exists(audioPath))
            throw new InvalidOperationException("FFmpeg completed but audio file was not created");
    }

    private static string TruncateText(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= maxLength) return text;
        return text[..(maxLength - 3)] + "...";
    }

    public class TranscriptionOptions
    {
        public string InputPath { get; set; } = "";
        public string? OutputPath { get; set; }
        public string? CachePath { get; set; }
        public bool Force { get; set; }
        public SubtitleTrack? CachedTrack { get; set; }
        public string ModelSize { get; set; } = "base";
        public string Language { get; set; } = "en";
        public bool Diarize { get; set; }
        public int? Threads { get; set; }

        /// <summary>
        ///     Start time in seconds (for time-limited transcription).
        /// </summary>
        public double? StartTime { get; set; }

        /// <summary>
        ///     Duration in seconds (for time-limited transcription).
        /// </summary>
        public double? Duration { get; set; }

        /// <summary>
        ///     Stream transcribed text to stdout as it's generated (for tool/pipe usage).
        /// </summary>
        public bool StreamToStdout { get; set; }

        /// <summary>
        ///     Quiet mode - suppress progress messages (only output transcribed text).
        /// </summary>
        public bool Quiet { get; set; }

        /// <summary>
        ///     Apply FFmpeg audio preprocessing filters for better speech recognition.
        ///     Default: true. Disable with --no-enhance for recordings where filtering hurts quality.
        /// </summary>
        public bool EnhanceAudio { get; set; } = true;

        /// <summary>
        ///     Pre-resolved path to FFmpeg binary. If null, will be resolved via FFmpegProvider.
        /// </summary>
        public string? FfmpegPath { get; set; }

        /// <summary>
        ///     Whether to suppress auto-downloading of FFmpeg.
        /// </summary>
        public bool NoAutoDownload { get; set; }
    }
}