using System.Security.Cryptography;
using System.Text;
using ConsoleImage.Core;
using ConsoleImage.Core.Subtitles;
using ConsoleImage.Transcription;

namespace ConsoleImage.Cli.Utilities;

/// <summary>Identify media before yt-dlp replaces a YouTube URL with expiring stream URLs.</summary>
internal static class TranscriptCache
{
    public static string? WhisperPath(string input, string model, string language, bool enhance, bool diarize,
        double? start = null, double? duration = null)
    {
        string source;
        if (YtdlpProvider.IsYouTubeUrl(input) && YtdlpProvider.ExtractVideoId(input) is { } id)
            source = $"yt-{id}";
        else if (File.Exists(input))
        {
            var file = new FileInfo(input);
            source = $"file-{Hash(file.FullName)}-{file.Length}-{file.LastWriteTimeUtc.Ticks}";
        }
        else return null;

        var settings = FormattableString.Invariant(
            $"{model.ToLowerInvariant()}|{language.ToLowerInvariant()}|{enhance}|{diarize}|{start ?? 0:R}|{duration:R}");
        return Path.Combine(SubtitleResolver.GetCacheDirectory(), $"{source}-whisper-{Hash(settings)}.vtt");
    }

    public static async Task<SubtitleTrack?> ReadWhisperAsync(string? path, string input, string model,
        string language, bool enhance, bool diarize, double? start, double? duration, CancellationToken ct)
    {
        if (path == null) return null;
        if (start.GetValueOrDefault() == 0 && duration == null) return await ReadAsync(path, ct);

        // A complete transcript can serve any clip. Range-specific results only serve that exact range.
        var full = await ReadAsync(WhisperPath(input, model, language, enhance, diarize), ct);
        if (full == null) return await ReadAsync(path, ct);
        var from = TimeSpan.FromSeconds(start ?? 0);
        var until = duration.HasValue ? from + TimeSpan.FromSeconds(duration.Value) : TimeSpan.MaxValue;
        var clip = new SubtitleTrack { SourceFile = full.SourceFile };
        foreach (var entry in full.Entries)
        {
            if (entry.EndTime <= from || entry.StartTime >= until) continue;
            clip.AddEntry(new SubtitleEntry
            {
                StartTime = entry.StartTime > from ? entry.StartTime - from : TimeSpan.Zero,
                EndTime = (entry.EndTime < until ? entry.EndTime : until) - from,
                Text = entry.Text
            });
        }
        return clip;
    }

    public static string CaptionPath(string id, string language) =>
        Path.Combine(SubtitleResolver.GetCacheDirectory(), $"yt-{id}-captions-{Hash(language.ToLowerInvariant())}.vtt");

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    public static async Task<SubtitleTrack?> ReadAsync(string? path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var track = await SubtitleParser.ParseAsync(path, ct);
            if (track.HasEntries) return track;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Ignoring unreadable subtitle cache: {ex.Message}");
        }
        return null;
    }

    public static IEnumerable<TranscriptSegment> Segments(SubtitleTrack track) =>
        track.Entries.Select(e => new TranscriptSegment
        {
            StartSeconds = e.StartTime.TotalSeconds, EndSeconds = e.EndTime.TotalSeconds, Text = e.Text
        });

    public static async Task SaveAsync(string? path, IEnumerable<TranscriptSegment> segments, bool diarize,
        CancellationToken ct)
    {
        if (path == null) return;
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await VttFormatter.WriteAsync(temp, segments, diarize, ct);
            File.Move(temp, path, overwrite: true);
            SubtitleResolver.CleanupSubtitleCache();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not cache subtitles: {ex.Message}");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
