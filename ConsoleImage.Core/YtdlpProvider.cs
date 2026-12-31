using ConsoleImage.Core.Subtitles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ConsoleImage.Core;

/// <summary>
///     Provides yt-dlp binary - from PATH, common locations, or auto-downloaded.
/// </summary>
public static class YtdlpProvider
{
    private static string? _resolvedPath;
    private static readonly object _lock = new();

    /// <summary>
    ///     Whitelist of valid browser names for --cookies-from-browser.
    ///     Prevents command injection attacks via this parameter.
    /// </summary>
    private static readonly HashSet<string> ValidBrowserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "chrome", "chromium", "edge", "firefox", "opera", "safari", "vivaldi"
    };

    // yt-dlp download URLs for different platforms
    private static readonly Dictionary<string, string> DownloadUrls = new()
    {
        ["win-x64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
        ["win-arm64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
        ["linux-x64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux",
        ["linux-arm64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux_aarch64",
        ["osx-x64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_macos",
        ["osx-arm64"] = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_macos"
    };

    // YouTube URL pattern
    private static readonly Regex YouTubeRegex = new(
        @"^(https?://)?(www\.)?(youtube\.com/(watch\?v=|shorts/|embed/|v/)|youtu\.be/)[\w\-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    ///     Get the local cache directory for yt-dlp binary.
    /// </summary>
    public static string CacheDirectory
    {
        get
        {
            // Try LocalApplicationData first (works on Windows, macOS)
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData)) return Path.Combine(localAppData, "consoleimage", "ytdlp");

            // On Linux/WSL, LocalApplicationData may return empty - use $HOME/.local/share
            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home)) return Path.Combine(home, ".local", "share", "consoleimage", "ytdlp");

            // Last resort: use temp directory
            return Path.Combine(Path.GetTempPath(), "consoleimage", "ytdlp");
        }
    }

    /// <summary>
    ///     Check if a URL is a YouTube video URL.
    /// </summary>
    public static bool IsYouTubeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        url = url.Trim().Trim('"', '\'');
        return YouTubeRegex.IsMatch(url);
    }

    /// <summary>
    ///     Validate browser name for --cookies-from-browser to prevent command injection.
    /// </summary>
    /// <param name="browserName">Browser name from user input.</param>
    /// <returns>True if valid, false otherwise.</returns>
    public static bool IsValidBrowserName(string? browserName)
    {
        if (string.IsNullOrWhiteSpace(browserName))
            return false;

        return ValidBrowserNames.Contains(browserName.Trim());
    }

    private static ProcessStartInfo CreateCommand(string executable, string url, string? browser,
        string? cookiesFile, params string[] options)
    {
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var args = info.ArgumentList;
        args.Add("--ignore-config");
        args.Add("--no-playlist");
        // Deno remains yt-dlp's first choice. Enable an installed Node as a fallback.
        if ((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Any(dir => Path.IsPathFullyQualified(dir) &&
                        File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node"))))
        {
            args.Add("--js-runtimes");
            args.Add("node");
        }
        if (!string.IsNullOrWhiteSpace(browser))
        {
            if (IsValidBrowserName(browser.Trim()))
            {
                args.Add("--cookies-from-browser");
                args.Add(browser.Trim().ToLowerInvariant());
            }
            else Console.Error.WriteLine("Warning: Invalid browser name for yt-dlp.");
        }
        else if (!string.IsNullOrWhiteSpace(cookiesFile))
        {
            if (File.Exists(cookiesFile))
            {
                args.Add("--cookies");
                args.Add(Path.GetFullPath(cookiesFile));
            }
            else Console.Error.WriteLine("Warning: Cookies file not found.");
        }
        foreach (var option in options) args.Add(option);
        args.Add("--");
        args.Add(url);
        return info;
    }

    private static CancellationTokenRegistration KillOnCancellation(Process process, CancellationToken ct)
        => ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already exited.
            catch (System.ComponentModel.Win32Exception) { }
        });

    /// <summary>
    ///     Gets path to yt-dlp executable, downloading if necessary.
    /// </summary>
    public static async Task<string> GetYtdlpPathAsync(
        string? customPath = null,
        IProgress<(string Status, double Progress)>? progress = null,
        CancellationToken ct = default)
    {
        // 1. Custom path takes priority
        if (!string.IsNullOrEmpty(customPath))
        {
            if (File.Exists(customPath))
                return customPath;

            throw new FileNotFoundException($"yt-dlp not found at: {customPath}");
        }

        // 2. Check if already resolved
        lock (_lock)
        {
            if (_resolvedPath != null && File.Exists(_resolvedPath))
                return _resolvedPath;
        }

        // 3. Check PATH and common locations
        var inPath = FindInPath();
        if (inPath != null)
        {
            lock (_lock)
            {
                _resolvedPath = inPath;
            }

            return inPath;
        }

        // 4. Check cache
        var cached = FindInCache();
        if (cached != null)
        {
            lock (_lock)
            {
                _resolvedPath = cached;
            }

            return cached;
        }

        // 5. Download
        progress?.Report(("yt-dlp not found, downloading...", 0));
        var downloaded = await DownloadYtdlpAsync(progress, ct);
        lock (_lock)
        {
            _resolvedPath = downloaded;
        }

        return downloaded;
    }

    /// <summary>
    ///     Check if yt-dlp is available without downloading.
    /// </summary>
    public static bool IsAvailable(string? customPath = null)
    {
        if (!string.IsNullOrEmpty(customPath)) return File.Exists(customPath);

        return FindInPath() != null || FindInCache() != null;
    }

    /// <summary>
    ///     Get yt-dlp location status for display.
    /// </summary>
    public static string GetStatus(string? customPath = null)
    {
        if (!string.IsNullOrEmpty(customPath))
            return File.Exists(customPath)
                ? $"Custom: {customPath}"
                : $"Not found at: {customPath}";

        var inPath = FindInPath();
        if (inPath != null) return $"System: {inPath}";

        var cached = FindInCache();
        if (cached != null) return $"Downloaded: {cached}";

        return "Not found (will download on first use)";
    }

    /// <summary>
    ///     Check if yt-dlp needs to be downloaded and return status information.
    /// </summary>
    /// <returns>Tuple of (needsDownload, statusMessage, downloadUrl)</returns>
    public static (bool NeedsDownload, string StatusMessage, string? DownloadUrl) GetDownloadStatus()
    {
        if (IsAvailable()) return (false, GetStatus(), null);

        var rid = GetRuntimeIdentifier();
        if (!DownloadUrls.TryGetValue(rid, out var url))
            return (false, $"No auto-download available for {rid}. Please install yt-dlp manually.", null);

        return (true, $"yt-dlp not found. Can auto-download (~10MB) to: {CacheDirectory}", url);
    }

    /// <summary>
    ///     Download yt-dlp with explicit user confirmation.
    /// </summary>
    public static async Task<string> DownloadAsync(
        IProgress<(string Status, double Progress)>? progress = null,
        CancellationToken ct = default)
    {
        if (IsAvailable()) return (await GetYtdlpPathAsync(null, null, ct))!;

        return await DownloadYtdlpAsync(progress, ct);
    }

    /// <summary>
    ///     Clear downloaded yt-dlp from cache.
    /// </summary>
    public static void ClearCache()
    {
        if (Directory.Exists(CacheDirectory))
            try
            {
                Directory.Delete(CacheDirectory, true);
            }
            catch
            {
            }

        lock (_lock)
        {
            _resolvedPath = null;
        }
    }

    /// <summary>
    ///     Get YouTube video stream information using yt-dlp.
    /// </summary>
    /// <param name="youtubeUrl">YouTube video URL.</param>
    /// <param name="ytdlpPath">Optional custom yt-dlp path.</param>
    /// <param name="maxHeight">Maximum video height for quality selection.</param>
    /// <param name="startTimeSeconds">Reserved for future use - FFmpeg handles seeking via -ss.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<YouTubeStreamInfo?> GetStreamInfoAsync(
        string youtubeUrl,
        string? ytdlpPath = null,
        int? maxHeight = null,
        double? startTimeSeconds = null,
        string? cookiesFromBrowser = null,
        string? cookiesFile = null,
        CancellationToken ct = default)
    {
        // Note: startTimeSeconds is not used here because --download-sections
        // only works when downloading, not with -g (URL extraction).
        // FFmpeg handles seeking via -ss when playing the stream.
        _ = startTimeSeconds; // Suppress unused parameter warning

        var ytdlp = ytdlpPath ?? FindInPath() ?? FindInCache();
        if (ytdlp == null)
            return null;

        // Build format selector - prefer direct MP4/WebM streams over HLS
        // [protocol!=m3u8] excludes HLS manifests which FFmpeg has trouble streaming
        // [protocol!=m3u8_native] excludes native HLS as well
        var format = maxHeight.HasValue
            ? $"best[height<={maxHeight}][protocol!*=m3u8]/bestvideo[height<={maxHeight}][protocol!*=m3u8]+bestaudio[protocol!*=m3u8]/best[height<={maxHeight}]/best"
            : "best[protocol!*=m3u8]/bestvideo[protocol!*=m3u8]+bestaudio[protocol!*=m3u8]/best";

        try
        {
            var startInfo = CreateCommand(ytdlp, youtubeUrl, cookiesFromBrowser, cookiesFile,
                // Some combined formats advertise a URL that returns HTTP 403.
                // Probe candidates so yt-dlp can fall back to separate working streams.
                "--check-formats", "--print", "%(title)j", "-g", "-f", format);
            using var process = new Process { StartInfo = startInfo };
            ct.ThrowIfCancellationRequested();
            process.Start();
            using var cancellation = KillOnCancellation(process, ct);

            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);

            var output = await outputTask;
            var error = await errorTask;

            if (process.ExitCode != 0)
            {
                Console.Error.WriteLine($"yt-dlp error: {error}");
                return null;
            }

            var lines = output.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return null;

            // JSON quoting keeps titles with URLs or line breaks out of the stream list.
            var urls = lines.Select(line => line.Trim()).Where(line =>
                Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https").ToArray();
            var titleLine = lines.FirstOrDefault(line => line.StartsWith('"'));
            using var titleJson = titleLine == null ? null : System.Text.Json.JsonDocument.Parse(titleLine);
            var title = titleJson?.RootElement.GetString();
            if (urls.Length == 0)
                return null;

            return new YouTubeStreamInfo
            {
                VideoUrl = urls[0],
                AudioUrl = urls.Length > 1 ? urls[1] : null,
                Title = title ?? "YouTube Video"
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Failed to extract YouTube URL: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     Download subtitles for a YouTube video.
    /// </summary>
    /// <param name="youtubeUrl">YouTube video URL.</param>
    /// <param name="outputDirectory">Directory to save subtitle file.</param>
    /// <param name="preferredLanguage">Preferred language code (default: "en").</param>
    /// <param name="ytdlpPath">Optional custom yt-dlp path.</param>
    /// <param name="cookiesFromBrowser">Browser to extract cookies from (chrome, firefox, etc.).</param>
    /// <param name="cookiesFile">Path to Netscape-format cookies file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Path to downloaded subtitle file, or null if not available.</returns>
    public static async Task<string?> DownloadSubtitlesAsync(
        string youtubeUrl,
        string outputDirectory,
        string? preferredLanguage = null,
        string? ytdlpPath = null,
        string? cookiesFromBrowser = null,
        string? cookiesFile = null,
        CancellationToken ct = default)
    {
        var ytdlp = ytdlpPath ?? FindInPath() ?? FindInCache();
        if (ytdlp == null)
            return null;

        var lang = preferredLanguage ?? "en";
        var videoId = ExtractVideoId(youtubeUrl) ?? "video";
        // Isolate each request so a failed download cannot return stale or wrong-language captions.
        var directory = Directory.CreateDirectory(Path.Combine(outputDirectory, Guid.NewGuid().ToString("N"))).FullName;
        var outputTemplate = Path.Combine(directory, $"{videoId}.%(ext)s");

        try
        {
            var startInfo = CreateCommand(ytdlp, youtubeUrl, cookiesFromBrowser, cookiesFile,
                "--skip-download", "--write-subs", "--write-auto-subs", "--sub-langs", lang,
                "--sub-format", "srt/vtt/best", "--convert-subs", "srt", "-o", outputTemplate);
            using var process = new Process { StartInfo = startInfo };
            ct.ThrowIfCancellationRequested();
            process.Start();
            using var cancellation = KillOnCancellation(process, ct);

            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);

            await process.WaitForExitAsync(ct);

            await outputTask;
            var error = await errorTask;
            // A conversion failure can leave a usable native WebVTT track.
            foreach (var extension in new[] { "srt", "vtt" })
                foreach (var file in Directory.EnumerateFiles(directory, $"{videoId}.*{extension}"))
                    if (new FileInfo(file).Length > 0 &&
                        (await SubtitleParser.ParseAsync(file, ct)).Entries.Count > 0)
                        return file;

            if (process.ExitCode != 0) Console.Error.WriteLine($"yt-dlp subtitles: {error}");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Failed to download subtitles: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    ///     Extract video ID from a YouTube URL.
    /// </summary>
    public static string? ExtractVideoId(string url)
    {
        // Match patterns:
        // https://www.youtube.com/watch?v=VIDEO_ID
        // https://youtu.be/VIDEO_ID
        // https://youtube.com/shorts/VIDEO_ID
        // https://www.youtube.com/embed/VIDEO_ID

        var patterns = new[]
        {
            @"[?&]v=([a-zA-Z0-9_-]{11})",
            @"youtu\.be/([a-zA-Z0-9_-]{11})",
            @"/shorts/([a-zA-Z0-9_-]{11})",
            @"/embed/([a-zA-Z0-9_-]{11})",
            @"/v/([a-zA-Z0-9_-]{11})"
        };

        foreach (var pattern in patterns)
        {
            var match = Regex.Match(url, pattern);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }

    private static string GetExecutableName()
    {
        return OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";
    }

    private static string? FindInPath()
    {
        var names = new[] { "yt-dlp", "yt-dlp.exe" };
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";

        foreach (var name in names)
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator))
            {
                var fullPath = Path.Combine(dir, name);
                if (File.Exists(fullPath)) return fullPath;
            }

            // Current directory
            if (File.Exists(name))
                return Path.GetFullPath(name);
        }

        // Common installation locations
        var commonPaths = GetCommonPaths();
        foreach (var path in commonPaths)
            if (File.Exists(path))
                return path;

        return null;
    }

    private static IEnumerable<string> GetCommonPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "yt-dlp", "yt-dlp.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "yt-dlp",
                "yt-dlp.exe");
            yield return @"C:\yt-dlp\yt-dlp.exe";
            // Python pip locations
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData",
                "Local", "Programs", "Python", "Python311", "Scripts", "yt-dlp.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData",
                "Local", "Programs", "Python", "Python310", "Scripts", "yt-dlp.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData",
                "Roaming", "Python", "Python311", "Scripts", "yt-dlp.exe");
        }
        else
        {
            yield return "/usr/local/bin/yt-dlp";
            yield return "/usr/bin/yt-dlp";
            yield return "/opt/homebrew/bin/yt-dlp";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin",
                "yt-dlp");
        }
    }

    private static string? FindInCache()
    {
        var exeName = GetExecutableName();
        if (!Directory.Exists(CacheDirectory)) return null;

        var cachePath = Path.Combine(CacheDirectory, exeName);
        return File.Exists(cachePath) ? cachePath : null;
    }

    private static async Task<string> DownloadYtdlpAsync(
        IProgress<(string Status, double Progress)>? progress,
        CancellationToken ct)
    {
        var rid = GetRuntimeIdentifier();
        if (!DownloadUrls.TryGetValue(rid, out var url))
            throw new PlatformNotSupportedException(
                $"No yt-dlp download available for {rid}. Please install manually: pip install yt-dlp");

        Directory.CreateDirectory(CacheDirectory);

        var exeName = GetExecutableName();
        var exePath = Path.Combine(CacheDirectory, exeName);

        progress?.Report(("Downloading yt-dlp...", 0.1));

        using var client = new HttpClient();
        client.Timeout = TimeSpan.FromMinutes(5);

        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1;
        await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream = File.Create(exePath);

        var buffer = new byte[81920];
        long bytesRead = 0;
        int read;

        while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            bytesRead += read;

            if (totalBytes > 0)
            {
                var pct = (double)bytesRead / totalBytes;
                progress?.Report(($"Downloading yt-dlp... {pct:P0}", 0.1 + pct * 0.8));
            }
        }

        fileStream.Close();

        // Set executable permission on Unix
        if (!OperatingSystem.IsWindows()) await SetExecutablePermissionAsync(exePath, ct);

        // On macOS, remove quarantine and ad-hoc sign downloaded binary.
        // Without this, Gatekeeper blocks execution of downloaded executables.
        if (OperatingSystem.IsMacOS()) await RemoveMacQuarantineAsync(exePath, ct);

        progress?.Report(("yt-dlp ready!", 1.0));
        return exePath;
    }

    private static async Task SetExecutablePermissionAsync(string path, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = $"+x \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process != null)
                await process.WaitForExitAsync(ct);
        }
        catch
        {
        }
    }

    /// <summary>
    ///     On macOS, remove quarantine attribute and ad-hoc sign a downloaded binary.
    ///     Downloaded files are quarantined by Gatekeeper and blocked from execution.
    /// </summary>
    private static async Task RemoveMacQuarantineAsync(string path, CancellationToken ct)
    {
        try
        {
            var xattr = new ProcessStartInfo("xattr", $"-d com.apple.quarantine \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var xattrProc = Process.Start(xattr);
            if (xattrProc != null)
                await xattrProc.WaitForExitAsync(ct);

            var codesign = new ProcessStartInfo("codesign", $"--force --sign - \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var codesignProc = Process.Start(codesign);
            if (codesignProc != null)
                await codesignProc.WaitForExitAsync(ct);
        }
        catch
        {
            // Best effort
        }
    }

    private static string GetRuntimeIdentifier()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x64",
            _ => "x64"
        };

        if (OperatingSystem.IsWindows()) return $"win-{arch}";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        if (OperatingSystem.IsMacOS()) return $"osx-{arch}";

        return "win-x64";
    }

    private static string DownloadFormat(int? height) => height.HasValue
        ? $"bestvideo[height<={height}][ext=mp4]+bestaudio[ext=m4a]/best[height<={height}][ext=mp4]/best[ext=mp4]/best"
        : "bestvideo[ext=mp4]+bestaudio[ext=m4a]/best[ext=mp4]/best";

    /// <summary>
    /// Let yt-dlp own the final move. A short playback can exit before the merge completes,
    /// so neither progress pipes nor a managed continuation can be required to finish it.
    /// </summary>
    public static void StartCacheDownload(string url, string path, int height, string? browser,
        string? cookies, string? ytdlpPath)
    {
        var executable = ytdlpPath ?? FindInPath() ?? FindInCache();
        if (executable == null) return;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var info = CreateCommand(executable, url, browser, cookies,
            "--quiet", "--no-warnings", "--no-progress", "--check-formats",
            "-f", DownloadFormat(height), "--merge-output-format", "mp4",
            "--paths", $"home:{directory}", "--paths", $"temp:{Path.Combine(directory, "pending")}",
            "-o", Path.GetFileName(path));
        info.RedirectStandardOutput = info.RedirectStandardError = false;
        try
        {
            using var process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Console.Error.WriteLine($"Could not start video caching: {ex.Message}");
        }
    }

    /// <summary>
    ///     Download a YouTube video to a local file for caching.
    /// </summary>
    /// <param name="youtubeUrl">YouTube video URL.</param>
    /// <param name="outputPath">Path to save the video file.</param>
    /// <param name="maxHeight">Maximum video height for quality selection.</param>
    /// <param name="progress">Progress callback.</param>
    /// <param name="cookiesFromBrowser">Browser to extract cookies from.</param>
    /// <param name="cookiesFile">Path to cookies file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if download succeeded.</returns>
    public static async Task<bool> DownloadVideoAsync(
        string youtubeUrl,
        string outputPath,
        int? maxHeight = null,
        IProgress<(string Status, double Progress)>? progress = null,
        string? cookiesFromBrowser = null,
        string? cookiesFile = null,
        CancellationToken ct = default,
        string? ytdlpPath = null)
    {
        var ytdlp = ytdlpPath ?? FindInPath() ?? FindInCache();
        if (ytdlp == null)
            return false;

        var format = DownloadFormat(maxHeight);

        // Ensure output directory exists
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Keep the real extension last so yt-dlp and FFmpeg agree on the merged filename.
        var partPath = Path.ChangeExtension(outputPath, ".part.mp4");
        try
        {
            var startInfo = CreateCommand(ytdlp, youtubeUrl, cookiesFromBrowser, cookiesFile,
                "--check-formats", "-f", format, "--merge-output-format", "mp4", "--newline", "--progress", "-o", partPath);
            using var process = new Process { StartInfo = startInfo };
            ct.ThrowIfCancellationRequested();
            process.Start();
            using var cancellation = KillOnCancellation(process, ct);

            var errorTask = process.StandardError.ReadToEndAsync(ct);
            var progressRegex = new Regex(@"\[download\]\s+(\d+(?:\.\d+)?)%");
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (progress == null) continue;
                var match = progressRegex.Match(line);
                if (match.Success && double.TryParse(match.Groups[1].Value,
                        System.Globalization.CultureInfo.InvariantCulture, out var pct))
                    progress.Report(($"Downloading: {pct:F0}%", pct / 100.0));
            }
            await process.WaitForExitAsync(ct);
            var error = await errorTask;
            var success = process.ExitCode == 0 && new FileInfo(partPath) is { Exists: true, Length: > 0 };
            if (!success) Console.Error.WriteLine($"yt-dlp download: {error}");
            if (success)
                File.Move(partPath, outputPath, true);

            return success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Failed to download video: {ex.Message}");
            return false;
        }
    }
}

/// <summary>
///     Information about a YouTube video stream.
/// </summary>
public class YouTubeStreamInfo
{
    /// <summary>Direct video stream URL.</summary>
    public required string VideoUrl { get; init; }

    /// <summary>Separate audio stream URL (null if combined with video).</summary>
    public string? AudioUrl { get; init; }

    /// <summary>Video title.</summary>
    public required string Title { get; init; }

    /// <summary>Whether this requires FFmpeg to merge video+audio.</summary>
    public bool RequiresMerge => AudioUrl != null;
}