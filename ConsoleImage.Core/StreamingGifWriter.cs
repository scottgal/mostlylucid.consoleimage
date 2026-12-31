using System.Text.RegularExpressions;
using OneImage;
using OneImage.Text;
using System.Numerics;

namespace ConsoleImage.Core;

/// <summary>
///     Collects frames and periodically writes a GIF checkpoint to disk.
/// </summary>
public sealed class StreamingGifWriter : IAsyncDisposable, IDisposable
{
    // Frames between checkpoints
    private const int MaxBufferedFrames = 50;
    private readonly GifWriterOptions _options;
    private readonly string _outputPath;
    private readonly string _tempPath;
    private int _bufferedSinceLastFlush;
    private bool _disposed;
    private Font? _font;
    private AnimationBuilder? _gif;
    private int _height;
    private int _width;

    public StreamingGifWriter(string outputPath, GifWriterOptions? options = null)
    {
        _outputPath = outputPath;
        _options = options ?? new GifWriterOptions();
        _tempPath = outputPath + ".tmp";
    }

    /// <summary>
    ///     Number of frames written so far.
    /// </summary>
    public int FrameCount { get; private set; }

    /// <summary>
    ///     Total duration in milliseconds.
    /// </summary>
    public double TotalDurationMs { get; private set; }

    /// <summary>
    ///     Check if we should stop adding frames based on limits.
    /// </summary>
    public bool ShouldStop =>
        (_options.MaxFrames.HasValue && FrameCount >= _options.MaxFrames.Value) ||
        (_options.MaxLengthSeconds.HasValue && TotalDurationMs / 1000.0 >= _options.MaxLengthSeconds.Value);

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _gif = null;

        if (File.Exists(_tempPath))
            try
            {
                File.Delete(_tempPath);
            }
            catch
            {
            }
    }

    /// <summary>
    ///     Add a raw image frame directly (for raw mode extraction).
    ///     This is the most memory-efficient path.
    /// </summary>
    public void AddImageFrame(PixelImage sourceImage, int delayMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (ShouldStop) return;

        EnsureInitialized(sourceImage.Width, sourceImage.Height);

        // Resize if needed
        var frameToAdd = sourceImage;
        var needsDispose = false;

        if (sourceImage.Width != _width || sourceImage.Height != _height)
        {
            frameToAdd = sourceImage.Clone();
            frameToAdd.Resize(_width, _height);
            needsDispose = true;
        }

        AddFrameToGif(frameToAdd, delayMs);

        if (needsDispose)
            frameToAdd.Dispose();

        FrameCount++;
        TotalDurationMs += delayMs;
        _bufferedSinceLastFlush++;

        // Write a checkpoint periodically
        if (_bufferedSinceLastFlush >= MaxBufferedFrames) FlushToTemp();
    }

    /// <summary>
    ///     Add an ASCII text frame (renders text to image).
    /// </summary>
    public void AddTextFrame(string asciiContent, int delayMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (ShouldStop) return;

        var lines = asciiContent.Split('\n');
        var maxWidth = lines.Max(l => StripAnsi(l).Length);
        var lineCount = lines.Length;

        // Calculate dimensions
        var charWidth = (int)(_options.FontSize * 6 / 10 * _options.Scale);
        var charHeight = (int)((_options.FontSize + 2) * _options.Scale);
        var scaledPadding = (int)(_options.Padding * _options.Scale);
        var imageWidth = maxWidth * charWidth + scaledPadding * 2;
        var imageHeight = lineCount * charHeight + scaledPadding * 2;

        EnsureInitialized(imageWidth, imageHeight);

        // Create and render frame
        using var frameImage = new PixelImage(imageWidth, imageHeight);
        frameImage.Clear(_options.BackgroundColor);

        _font ??= GetMonospaceFont((int)(_options.FontSize * _options.Scale));

        var y = scaledPadding;
        foreach (var line in lines)
        {
            DrawColoredLine(frameImage, line, scaledPadding, y, charWidth, _font);
            y += charHeight;
        }

        AddFrameToGif(frameImage, delayMs);

        FrameCount++;
        TotalDurationMs += delayMs;
        _bufferedSinceLastFlush++;

        if (_bufferedSinceLastFlush >= MaxBufferedFrames) FlushToTemp();
    }

    /// <summary>
    ///     Add a ColorBlock frame.
    /// </summary>
    public void AddColorBlockFrame(ColorBlockFrame frame, int delayMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (ShouldStop) return;

        using var image = RenderColorBlocksToImage(frame);
        EnsureInitialized(image.Width, image.Height);
        AddFrameToGif(image, delayMs);

        FrameCount++;
        TotalDurationMs += delayMs;
        _bufferedSinceLastFlush++;

        if (_bufferedSinceLastFlush >= MaxBufferedFrames) FlushToTemp();
    }

    /// <summary>
    ///     Add a Braille frame.
    /// </summary>
    public void AddBrailleFrame(BrailleFrame frame, int delayMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (ShouldStop) return;

        using var image = GifWriter.RenderBrailleFrameToImage(frame, _options.Scale, _options.BackgroundColor);
        EnsureInitialized(image.Width, image.Height);
        AddFrameToGif(image, delayMs);

        FrameCount++;
        TotalDurationMs += delayMs;
        _bufferedSinceLastFlush++;

        if (_bufferedSinceLastFlush >= MaxBufferedFrames) FlushToTemp();
    }

    private void EnsureInitialized(int width, int height)
    {
        if (_gif != null) return;

        _width = width;
        _height = height;
        _gif = new AnimationBuilder(width, height, _options.LoopCount);
    }

    private void AddFrameToGif(PixelImage frameImage, int delayMs)
    {
        _gif!.Add(frameImage, delayMs);
    }

    /// <summary>
    ///     Write a checkpoint to the temporary file.
    /// </summary>
    private void FlushToTemp()
    {
        if (_gif == null || FrameCount <= 1) return;
        _gif.SaveGif(_tempPath, _options.MaxColors);
        _bufferedSinceLastFlush = 0;
    }

    /// <summary>
    ///     Finalize and save the GIF.
    /// </summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (_gif == null || FrameCount == 0)
            throw new InvalidOperationException("No frames to save");

        await Task.Run(() =>
        {
            _gif.SaveGif(_outputPath, _options.MaxColors, ct);

            // Clean up temp file
            if (File.Exists(_tempPath))
                try
                {
                    File.Delete(_tempPath);
                }
                catch
                {
                }
        }, ct);
    }

    /// <summary>
    ///     Save synchronously.
    /// </summary>
    public void Save()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StreamingGifWriter));
        if (_gif == null || FrameCount == 0)
            throw new InvalidOperationException("No frames to save");

        _gif.SaveGif(_outputPath, _options.MaxColors);

        if (File.Exists(_tempPath))
            try
            {
                File.Delete(_tempPath);
            }
            catch
            {
            }
    }

    #region Rendering helpers

    private PixelImage RenderColorBlocksToImage(ColorBlockFrame frame)
    {
        var lines = frame.Content.Split('\n');
        var width = lines.Max(l => StripAnsi(l).Length);
        var height = lines.Length * 2;

        var pixelSize = Math.Max(1, (int)(_options.Scale * 4));
        var image = new PixelImage(width * pixelSize, height * pixelSize);
        image.Clear(_options.BackgroundColor);

        for (var lineY = 0; lineY < lines.Length; lineY++)
        {
            var cells = ParseColorBlockLine(lines[lineY]);
            for (var x = 0; x < cells.Count; x++)
            {
                var (topColor, bottomColor) = cells[x];

                for (var py = 0; py < pixelSize; py++)
                for (var px = 0; px < pixelSize; px++)
                    image[x * pixelSize + px, lineY * 2 * pixelSize + py] = topColor;

                for (var py = 0; py < pixelSize; py++)
                for (var px = 0; px < pixelSize; px++)
                    image[x * pixelSize + px, (lineY * 2 + 1) * pixelSize + py] = bottomColor;
            }
        }

        return image;
    }

    private static readonly Regex AnsiOrCharRegex =
        new(@"\x1b\[([0-9;]*)m|([^\x1b])", RegexOptions.Compiled);

    private List<(Rgba32 Top, Rgba32 Bottom)> ParseColorBlockLine(string line)
    {
        var result = new List<(Rgba32, Rgba32)>();
        var currentFg = _options.ForegroundColor;
        var currentBg = _options.BackgroundColor;

        foreach (Match match in AnsiOrCharRegex.Matches(line))
            if (match.Groups[1].Success)
            {
                var codes = match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries);
                (currentFg, currentBg) = ParseColorBlockCodes(codes, currentFg, currentBg);
            }
            else if (match.Groups[2].Success)
            {
                var c = match.Groups[2].Value[0];
                var (top, bottom) = c switch
                {
                    '▀' => (currentFg, currentBg),
                    '▄' => (currentBg, currentFg),
                    '█' => (currentFg, currentFg),
                    ' ' => (currentBg, currentBg),
                    _ => (currentFg, currentBg)
                };
                result.Add((top, bottom));
            }

        return result;
    }

    private (Rgba32 Fg, Rgba32 Bg) ParseColorBlockCodes(string[] codes, Rgba32 currentFg, Rgba32 currentBg)
    {
        for (var i = 0; i < codes.Length; i++)
        {
            if (!int.TryParse(codes[i], out var code)) continue;

            switch (code)
            {
                case 0:
                    currentFg = _options.ForegroundColor;
                    currentBg = _options.BackgroundColor;
                    break;
                case 38:
                    if (i + 1 < codes.Length && codes[i + 1] == "2" && i + 4 < codes.Length)
                        if (int.TryParse(codes[i + 2], out var r) &&
                            int.TryParse(codes[i + 3], out var g) &&
                            int.TryParse(codes[i + 4], out var b))
                        {
                            currentFg = new Rgba32((byte)r, (byte)g, (byte)b, 255);
                            i += 4;
                        }

                    break;
                case 48:
                    if (i + 1 < codes.Length && codes[i + 1] == "2" && i + 4 < codes.Length)
                        if (int.TryParse(codes[i + 2], out var r) &&
                            int.TryParse(codes[i + 3], out var g) &&
                            int.TryParse(codes[i + 4], out var b))
                        {
                            currentBg = new Rgba32((byte)r, (byte)g, (byte)b, 255);
                            i += 4;
                        }

                    break;
            }
        }

        return (currentFg, currentBg);
    }

    private Rgba32 ParseAnsiCodes(string[] codes, Rgba32 currentColor)
    {
        if (codes.Length == 0) return _options.ForegroundColor;

        for (var i = 0; i < codes.Length; i++)
        {
            if (!int.TryParse(codes[i], out var code)) continue;

            switch (code)
            {
                case 0:
                    currentColor = _options.ForegroundColor;
                    break;
                case 38:
                    if (i + 1 < codes.Length && codes[i + 1] == "2" && i + 4 < codes.Length)
                        if (int.TryParse(codes[i + 2], out var r) &&
                            int.TryParse(codes[i + 3], out var g) &&
                            int.TryParse(codes[i + 4], out var b))
                        {
                            currentColor = new Rgba32((byte)r, (byte)g, (byte)b, 255);
                            i += 4;
                        }

                    break;
            }
        }

        return currentColor;
    }

    private void DrawColoredLine(PixelImage image, string line, int startX, int y, int charWidth, Font font)
    {
        var segments = ParseAnsiColors(line);
        var x = startX;

        foreach (var (text, color) in segments)
        {
            if (string.IsNullOrEmpty(text)) continue;

            image.Draw(ctx => ctx.DrawText(text, new TextOptions(font) { Origin = new Vector2(x, y) }, color));
            x += text.Length * charWidth;
        }
    }

    private static readonly Regex AnsiColorRegex =
        new(@"\x1b\[([0-9;]*)m", RegexOptions.Compiled);

    private List<(string Text, Rgba32 Color)> ParseAnsiColors(string text)
    {
        var result = new List<(string Text, Rgba32 Color)>();
        var currentColor = _options.ForegroundColor;
        var lastIndex = 0;

        foreach (Match match in AnsiColorRegex.Matches(text))
        {
            if (match.Index > lastIndex)
            {
                var segment = text.Substring(lastIndex, match.Index - lastIndex);
                if (!string.IsNullOrEmpty(segment))
                    result.Add((segment, currentColor));
            }

            var codes = match.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries);
            currentColor = ParseAnsiCodes(codes, currentColor);

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            var remaining = text.Substring(lastIndex);
            if (!string.IsNullOrEmpty(remaining))
                result.Add((remaining, currentColor));
        }

        return result;
    }

    private static Font GetMonospaceFont(int size)
    {
        try
        {
            if (SystemFonts.TryGet("Consolas", out var family) ||
                SystemFonts.TryGet("Courier New", out family) ||
                SystemFonts.TryGet("DejaVu Sans Mono", out family) ||
                SystemFonts.TryGet("Liberation Mono", out family) ||
                SystemFonts.TryGet("monospace", out family))
                return family.CreateFont(size);

            var fallback = SystemFonts.FamilyNames.Select(SystemFonts.Get).FirstOrDefault();
            if (fallback != null) return fallback.CreateFont(size);
        }
        catch
        {
        }

        throw new InvalidOperationException("No fonts available for GIF rendering.");
    }

    private static readonly Regex StripAnsiRegex =
        new(@"\x1b\[[0-9;]*m", RegexOptions.Compiled);

    private static string StripAnsi(string text)
    {
        return StripAnsiRegex.Replace(text, "");
    }

    #endregion
}