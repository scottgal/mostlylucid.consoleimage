// ASCII Art Renderer - C# implementation based on Alex Harri's approach
// Original article: https://alexharri.com/blog/ascii-rendering
// Main renderer class for converting images to ASCII art

using System.Buffers;
using OneImage;

namespace ConsoleImage.Core;

/// <summary>
///     High-quality ASCII art renderer using shape-matching algorithm.
///     Based on Alex Harri's approach: https://alexharri.com/blog/ascii-rendering
/// </summary>
public class AsciiRenderer : IDisposable
{
    // Three by four source pixels per region, six regions per glyph.
    private const int CellWidth = 6;
    private const int CellHeight = 12;

    private readonly CharacterMap _characterMap;
    private readonly RenderOptions _options;
    private bool _disposed;
    private int _lastBufferSize;

    // Reusable pixel buffer to avoid repeated allocations
    private Rgba32[]? _pixelBuffer;

    public AsciiRenderer(RenderOptions? options = null)
    {
        ConsoleHelper.EnableAnsiSupport();
        _options = options ?? RenderOptions.Default;
        _characterMap = new CharacterMap(
            _options.EffectiveCharacterSet,
            _options.FontFamily
        );
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_pixelBuffer != null)
        {
            ArrayPool<Rgba32>.Shared.Return(_pixelBuffer);
            _pixelBuffer = null;
        }

        GC.SuppressFinalize(this);
    }

    public AsciiFrame RenderFile(string path)
    {
        using var image = PixelImage.Load(path);
        return RenderImage(image);
    }

    public AsciiFrame RenderStream(Stream stream)
    {
        using var image = PixelImage.Load(stream);
        return RenderImage(image);
    }

    public AsciiFrame RenderImage(PixelImage image)
    {
        var (width, height) = _options.CalculateDimensions(image.Width, image.Height);

        // Calculate cell size - we want higher resolution sampling
        var cellWidth = CellWidth;
        var cellHeight = CellHeight;

        // Resize to exact multiple of cell size
        var targetWidth = width * cellWidth;
        var targetHeight = height * cellHeight;

        using var resized = image.Resized(targetWidth, targetHeight, _options.EnableEdgeDetection);

        PixelImage? processed = null;

        // Determine background thresholds
        var lightThreshold = _options.BackgroundThreshold;
        var darkThreshold = _options.DarkBackgroundThreshold;
        var shouldInvert = _options.Invert;

        // Auto-detect if enabled
        if (_options.AutoBackgroundSuppression && !lightThreshold.HasValue && !darkThreshold.HasValue)
        {
            var (lt, dt, inv) = DetectBackgroundType(resized);
            lightThreshold = lt;
            darkThreshold = dt;
            if (inv) shouldInvert = true;
        }

        // Apply background suppression if any threshold is set
        if (lightThreshold.HasValue || darkThreshold.HasValue)
            processed = ApplyBackgroundSuppression(resized, lightThreshold, darkThreshold);

        var sourceImage = processed ?? resized;

        try
        {
            return RenderFromImage(sourceImage, width, height, cellWidth, cellHeight, 0, shouldInvert);
        }
        finally
        {
            processed?.Dispose();
        }
    }

    private AsciiFrame RenderFromImage(PixelImage image, int width, int height,
        int cellWidth, int cellHeight, int delayMs,
        bool shouldInvert = false, Rgba32[]? localPixelBuffer = null)
    {
        var characters = new char[height, width];
        var colors = _options.UseColor ? new Rgb24[height, width] : null;

        // Copy pixels to flat buffer for fast access (avoids image[x,y] overhead)
        var imgWidth = image.Width;
        var imgHeight = image.Height;
        var totalPixels = imgWidth * imgHeight;

        Rgba32[] pixelData;

        if (localPixelBuffer != null)
        {
            // Caller-provided buffer (thread-safe for parallel GIF rendering)
            pixelData = localPixelBuffer;
        }
        else
        {
            // Use shared instance buffer (single-threaded path)
            if (_pixelBuffer == null || _lastBufferSize < totalPixels)
            {
                if (_pixelBuffer != null)
                    ArrayPool<Rgba32>.Shared.Return(_pixelBuffer);
                _pixelBuffer = ArrayPool<Rgba32>.Shared.Rent(totalPixels);
                _lastBufferSize = totalPixels;
            }
            pixelData = _pixelBuffer;
        }

        image.CopyPixelDataTo(pixelData.AsSpan(0, totalPixels));

        var vectors = new ShapeVector[height, width];
        float[,]? edgeMagnitudes = null, edgeAngles = null;
        if (_options.EnableEdgeDirectionChars)
            (edgeMagnitudes, edgeAngles) = EdgeDirection.ComputeEdges(image, width, height);

        void Rows(Action<int> process)
        {
            if (_options.UseParallelProcessing && height > 4) Parallel.For(0, height, process);
            else for (var y = 0; y < height; y++) process(y);
        }

        Rows(y =>
        {
            for (var x = 0; x < width; x++)
            {
                var start = y * cellHeight * imgWidth + x * cellWidth;
                vectors[y, x] = SampleCell(pixelData, start, imgWidth, shouldInvert, out var color);
                if (colors != null) colors[y, x] = color;
            }
        });

        // Read all neighbors from the original grid so scan order cannot alter edges.
        var adjusted = new ShapeVector[height, width];
        Rows(y =>
        {
            for (var x = 0; x < width; x++)
            {
                var vector = vectors[y, x];
                if (_options.ContrastPower > 1)
                {
                    if (_options.DirectionalContrastStrength > 0)
                        vector = ApplyDirectionalContrast(vectors, x, y, _options.DirectionalContrastStrength,
                            _options.ContrastPower);
                    vector = vector.ApplyContrast(_options.ContrastPower);
                }
                adjusted[y, x] = vector;
            }
        });
        if (_options.EnableDithering)
            adjusted = Dithering.ApplyToShapeVectors(adjusted, _characterMap.Count);

        Rows(y =>
        {
            for (var x = 0; x < width; x++)
            {
                var glyph = _characterMap.FindBestMatch(adjusted[y, x]);
                if (edgeMagnitudes != null && edgeAngles != null)
                {
                    var edge = EdgeDirection.GetDirectionalChar(edgeAngles[y, x], edgeMagnitudes[y, x], 0.35f);
                    if (edge.HasValue && _options.EffectiveCharacterSet.Contains(edge.Value))
                        glyph = edge.Value;
                }
                characters[y, x] = glyph;
                if (colors != null)
                    colors[y, x] = FitForeground(colors[y, x], glyph, shouldInvert);
            }
        });
        return new AsciiFrame(characters, colors, delayMs);
    }

    private ShapeVector SampleCell(Rgba32[] pixels, int start, int stride, bool darkTerminal, out Rgb24 color)
    {
        Span<float> samples = stackalloc float[6];
        samples.Clear();
        float r = 0, g = 0, b = 0, total = 0;
        for (var y = 0; y < CellHeight; y++)
        for (var x = 0; x < CellWidth; x++)
        {
            var pixel = pixels[start + y * stride + x];
            var luma = BrightnessHelper.GetBrightness(pixel);
            // The matcher compares ink, so invert luminance before matching.
            // Printable ASCII is ordered by code point, not by ink density.
            var ink = (darkTerminal ? luma : 1 - luma) * (pixel.A / 255f);
            samples[(y / 4) * 2 + x / 3] += ink;
            r += pixel.R * ink;
            g += pixel.G * ink;
            b += pixel.B * ink;
            total += ink;
        }
        for (var i = 0; i < samples.Length; i++) samples[i] /= 12;
        color = _options.UseColor && total > 0
            ? new Rgb24((byte)MathF.Round(r / total), (byte)MathF.Round(g / total), (byte)MathF.Round(b / total))
            : default;
        return new ShapeVector(samples);
    }

    private Rgb24 FitForeground(Rgb24 color, char glyph, bool darkTerminal)
    {
        var peak = Math.Max(color.R, Math.Max(color.G, color.B));
        if (peak == 0) return color;
        var gain = _options.Gamma == 1 ? 1f : MathF.Pow(peak / 255f, _options.Gamma - 1);
        if (darkTerminal)
        {
            // Dot density already carries tone. Compensate in approximately linear
            // light, relative to the densest glyph, without clipping the hue.
            var shape = _characterMap.GetVector(glyph);
            var density = (shape[0] + shape[1] + shape[2] + shape[3] + shape[4] + shape[5]) / 6;
            gain /= MathF.Sqrt(Math.Max(0.1f, density));
        }
        gain = Math.Min(gain, 255f / peak);
        var step = _options.ColorCount is > 0 ? Math.Max(1, 256 / _options.ColorCount.Value)
            : _options.EnableTemporalStability ? Math.Max(1, _options.ColorStabilityThreshold / 2) : 1;
        byte Channel(byte value) => (byte)((int)MathF.Round(value * gain) / step * step);
        return new Rgb24(Channel(color.R), Channel(color.G), Channel(color.B));
    }

    private static ShapeVector ApplyDirectionalContrast(ShapeVector[,] grid, int x, int y, float strength, float power)
    {
        var cell = grid[y, x];
        var left = x > 0 ? grid[y, x - 1] : default;
        var right = x + 1 < grid.GetLength(1) ? grid[y, x + 1] : default;
        var above = y > 0 ? grid[y - 1, x] : default;
        var below = y + 1 < grid.GetLength(0) ? grid[y + 1, x] : default;
        var exponent = (power - 1) * Math.Clamp(strength, 0, 1);
        // A brighter neighbor sets the normalization scale. Never copy its ink.
        float Adjust(float value, float neighbor) =>
            neighbor <= value ? value : value * MathF.Pow(value / neighbor, exponent);
        return new ShapeVector(
            Adjust(cell.TopLeft, Math.Max(left.TopRight, above.BottomLeft)),
            Adjust(cell.TopRight, Math.Max(right.TopLeft, above.BottomRight)),
            Adjust(cell.MiddleLeft, left.MiddleRight),
            Adjust(cell.MiddleRight, right.MiddleLeft),
            Adjust(cell.BottomLeft, Math.Max(left.BottomRight, below.TopLeft)),
            Adjust(cell.BottomRight, Math.Max(right.BottomLeft, below.TopRight)));
    }

    private static PixelImage ApplyBackgroundSuppression(PixelImage source, float? lightThreshold,
        float? darkThreshold)
    {
        var result = source.Clone();

        result.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    ref var pixel = ref row[x];
                    var brightness = (pixel.R * 0.299f + pixel.G * 0.587f + pixel.B * 0.114f) / 255f;

                    // Light background suppression: leave bright pixels blank
                    if (lightThreshold.HasValue && brightness > lightThreshold.Value)
                        pixel = default;
                    // Dark background suppression: leave dark pixels blank
                    else if (darkThreshold.HasValue && brightness < darkThreshold.Value)
                        pixel = default;
                }
            }
        });

        return result;
    }

    private static (float? lightThreshold, float? darkThreshold, bool shouldInvert) DetectBackgroundType(
        PixelImage image)
    {
        // Sample edge pixels to determine background type
        var sampleCount = 0;
        float totalBrightness = 0;
        var brightCount = 0;
        var darkCount = 0;

        void SamplePixel(int x, int y)
        {
            if (x >= 0 && x < image.Width && y >= 0 && y < image.Height)
            {
                var pixel = image[x, y];
                var brightness = (pixel.R * 0.299f + pixel.G * 0.587f + pixel.B * 0.114f) / 255f;
                totalBrightness += brightness;
                sampleCount++;

                if (brightness > 0.7f) brightCount++;
                else if (brightness < 0.3f) darkCount++;
            }
        }

        // Sample top and bottom edges
        for (var x = 0; x < image.Width; x += Math.Max(1, image.Width / 50))
        {
            SamplePixel(x, 0);
            SamplePixel(x, image.Height - 1);
        }

        // Sample left and right edges
        for (var y = 0; y < image.Height; y += Math.Max(1, image.Height / 50))
        {
            SamplePixel(0, y);
            SamplePixel(image.Width - 1, y);
        }

        // Sample corners more heavily
        var cornerSize = Math.Min(10, Math.Min(image.Width, image.Height) / 10);
        for (var i = 0; i < cornerSize; i++)
        for (var j = 0; j < cornerSize; j++)
        {
            SamplePixel(i, j); // Top-left
            SamplePixel(image.Width - 1 - i, j); // Top-right
            SamplePixel(i, image.Height - 1 - j); // Bottom-left
            SamplePixel(image.Width - 1 - i, image.Height - 1 - j); // Bottom-right
        }

        if (sampleCount == 0) return (null, null, false);

        var avgBrightness = totalBrightness / sampleCount;
        var darkRatio = (float)darkCount / sampleCount;
        var brightRatio = (float)brightCount / sampleCount;

        // Strong dark background (like space images) - INVERT output so black becomes space
        if (darkRatio > 0.5f && avgBrightness < 0.3f) return (null, null, true); // Invert instead of threshold
        // Strong light background
        if (brightRatio > 0.6f && avgBrightness > 0.75f) return (0.85f, null, false);

        return (null, null, false);
    }

    public IReadOnlyList<AsciiFrame> RenderGif(string path)
    {
        using var image = PixelImage.Load(path);
        return RenderGifFrames(image);
    }

    public IReadOnlyList<AsciiFrame> RenderGifStream(Stream stream)
    {
        using var image = PixelImage.Load(stream);
        return RenderGifFrames(image);
    }

    private List<AsciiFrame> RenderGifFrames(PixelImage image)
    {
        var (width, height) = _options.CalculateDimensions(image.Width, image.Height);

        var cellWidth = CellWidth;
        var cellHeight = CellHeight;

        // Determine frame step for sampling (skip frames for efficiency)
        var frameStep = Math.Max(1, _options.FrameSampleRate);

        // Calculate how many frames we'll actually render
        var frameCount = (image.Frames.Count + frameStep - 1) / frameStep;
        var frames = new AsciiFrame[frameCount];
        var frameIndices = new int[frameCount];
        for (var i = 0; i < frameCount; i++) frameIndices[i] = i * frameStep;

        // Render frames in parallel with per-frame pixel buffers to avoid race conditions.
        // Each frame gets its own buffer from ArrayPool so RenderFromImage doesn't share state.
        var targetWidth = width * cellWidth;
        var targetHeight = height * cellHeight;
        var bufferSize = targetWidth * targetHeight;

        Parallel.For(0, frameCount, new ParallelOptions
        {
            MaxDegreeOfParallelism = _options.UseParallelProcessing ? -1 : 1
        }, i =>
        {
            var localBuffer = ArrayPool<Rgba32>.Shared.Rent(bufferSize);
            try
            {
                frames[i] = RenderGifFrame(image, frameIndices[i], width, height,
                    cellWidth, cellHeight, frameStep, localBuffer);
            }
            finally
            {
                ArrayPool<Rgba32>.Shared.Return(localBuffer);
            }
        });

        return frames.ToList();
    }

    private AsciiFrame RenderGifFrame(PixelImage image, int frameIndex, int width, int height,
        int cellWidth, int cellHeight, int frameStep = 1, Rgba32[]? localPixelBuffer = null)
    {
        var delayMs = FrameTiming.GetFrameDelayMs(image.Frames[frameIndex]);
        // Adjust delay to account for skipped frames
        delayMs = (int)(delayMs * frameStep / _options.AnimationSpeedMultiplier);

        using var frameImage = image.CloneFrame(frameIndex);

        var targetWidth = width * cellWidth;
        var targetHeight = height * cellHeight;

        using var resized = frameImage.Resized(targetWidth, targetHeight, _options.EnableEdgeDetection);

        PixelImage? processed = null;

        // Determine background thresholds
        var lightThreshold = _options.BackgroundThreshold;
        var darkThreshold = _options.DarkBackgroundThreshold;
        var shouldInvert = _options.Invert;

        // Auto-detect if enabled
        if (_options.AutoBackgroundSuppression && !lightThreshold.HasValue && !darkThreshold.HasValue)
        {
            var (lt, dt, inv) = DetectBackgroundType(resized);
            lightThreshold = lt;
            darkThreshold = dt;
            if (inv) shouldInvert = true;
        }

        // Apply background suppression if any threshold is set
        if (lightThreshold.HasValue || darkThreshold.HasValue)
            processed = ApplyBackgroundSuppression(resized, lightThreshold, darkThreshold);

        var sourceImage = processed ?? resized;

        try
        {
            return RenderFromImage(sourceImage, width, height, cellWidth, cellHeight, delayMs, shouldInvert, localPixelBuffer);
        }
        finally
        {
            processed?.Dispose();
        }
    }

}
