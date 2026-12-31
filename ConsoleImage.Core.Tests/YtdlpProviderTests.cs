namespace ConsoleImage.Core.Tests;

public class YtdlpProviderTests
{
    [Fact]
    public async Task CustomExecutableHandlesSplitStreamsCaptionsAndCacheFiles()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX fixture
        var directory = Directory.CreateTempSubdirectory("consoleimage yt ");
        try
        {
            var script = Path.Combine(directory.FullName, "fake yt-dlp");
            await File.WriteAllTextAsync(script, """
                #!/bin/sh
                set -eu
                mode=stream
                while [ "$#" -gt 0 ]; do
                  case "$1" in
                    --write-subs) mode=subs ;;
                    --merge-output-format) mode=cache ;;
                    -o) shift; output="$1" ;;
                    --) shift; break ;;
                  esac
                  shift
                done
                [ "$#" = 1 ] && [ "$1" = 'https://youtu.be/abcdefghijk?t=1&x="two words"' ] || exit 2
                case "$mode" in
                  stream) printf '%s\n' '"See https://example.org/"' https://example.org/video https://example.org/audio ;;
                  subs) printf 'WEBVTT\n\n00:00:00.000 --> 00:00:01.000\nHello\n' > "${output%.*}.en.vtt"; exit 1 ;;
                  cache) printf 'video' > "$output" ;;
                esac
                """);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            const string url = "https://youtu.be/abcdefghijk?t=1&x=\"two words\"";
            var streams = await YtdlpProvider.GetStreamInfoAsync(url, script);
            Assert.Equal("See https://example.org/", streams?.Title);
            Assert.Equal("https://example.org/video", streams?.VideoUrl);
            Assert.Equal("https://example.org/audio", streams?.AudioUrl);

            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "abcdefghijk.fr.srt"), "unrelated");
            var subtitles = await YtdlpProvider.DownloadSubtitlesAsync(url, directory.FullName, "en", script);
            Assert.EndsWith(".en.vtt", subtitles);
            var video = Path.Combine(directory.FullName, "cached clip.mp4");
            Assert.True(await YtdlpProvider.DownloadVideoAsync(url, video, ytdlpPath: script));
            Assert.Equal("video", await File.ReadAllTextAsync(video));
            Assert.False(File.Exists(Path.ChangeExtension(video, ".part.mp4")));
        }
        finally { directory.Delete(true); }
    }
}
