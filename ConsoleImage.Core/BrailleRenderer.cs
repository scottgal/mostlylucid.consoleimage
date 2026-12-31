// Braille character renderer - 2x4 dots per cell for high resolution output
// Each braille character represents an 8-dot grid (2 wide x 4 tall)

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using OneImage;

namespace ConsoleImage.Core;

/// <summary>
///     Renders images using Unicode braille characters for maximum resolution.
///     Each character cell displays a 2x4 pixel grid (8 dots), giving 2x horizontal
///     and 4x vertical resolution compared to regular ASCII.
/// </summary>
public class BrailleRenderer : IDisposable
{
    // Braille character base (U+2800 = empty braille)
    private const char BrailleBase = '\u2800';

    // Braille bit positions (standard Unicode encoding):
    // Pos:  1  4    Bits: 0x01  0x08
    //       2  5          0x02  0x10
    //       3  6          0x04  0x20
    //       7  8          0x40  0x80
    // Full block (⣿) = 0xFF

    // Pre-computed ANSI escape sequences for common greyscale values (0-255)
    // Saves string allocations for repeated colors
    private static readonly string[] GreyscaleEscapes = InitGreyscaleEscapes();

    // Pre-computed sin/cos for concentric ring sampling around braille dot centers
    private static readonly (float Cos, float Sin)[] InnerRingAngles = PrecomputeAngles(4, 0);
    private static readonly (float Cos, float Sin)[] OuterRingAngles = PrecomputeAngles(8, MathF.PI / 8);

    private readonly BrailleCharacterMap _brailleMap = new();
    private readonly RenderOptions _options;

    // Reusable buffers to reduce GC pressure during video playback
    private float[]? _brightnessBuffer;
    private Rgba32[]? _colorsBuffer;
    private bool _disposed;
    private float[]? _ditheringBuffer;
    private int _lastBufferSize;

    public BrailleRenderer(RenderOptions? options = null)
    {
        ConsoleHelper.EnableAnsiSupport();
        _options = options ?? new RenderOptions();
    }

    private static (float Cos, float Sin)[] PrecomputeAngles(int count, float offset)
    {
        var angles = new (float Cos, float Sin)[count];
        for (var i = 0; i < count; i++)
        {
            var angle = i * MathF.PI * 2 / count + offset;
            angles[i] = (MathF.Cos(angle), MathF.Sin(angle));
        }
        return angles;
    }

    /// <summary>
    ///     Sample 8 braille dot positions from brightness data using concentric ring sampling.
    ///     Each dot center is sampled with rings for accuracy, converting brightness to coverage.
    ///     Dot centers in normalized cell coords: col 0 at x=0.25, col 1 at x=0.75
    ///     Rows at y = 0.125, 0.375, 0.625, 0.875 (evenly spaced in 4 rows).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleBrailleCell(float[] brightness, int pixelWidth, int pixelHeight,
        int px, int py, Span<float> target8)
    {
        const float radius = 0.35f;

        for (var row = 0; row < 4; row++)
        {
            var centerY = py + row + 0.5f;
            for (var col = 0; col < 2; col++)
            {
                var centerX = px + col + 0.5f;
                var dotIdx = row * 2 + col;

                float total = 0;
                var count = 0;

                // Center point
                var ix = (int)centerX;
                var iy = (int)centerY;
                if ((uint)ix < (uint)pixelWidth && (uint)iy < (uint)pixelHeight)
                {
                    total += 1f - brightness[iy * pixelWidth + ix];
                    count++;
                }

                // Inner ring (4 points at 0.5 * radius)
                var innerR = radius * 0.5f;
                for (var i = 0; i < 4; i++)
                {
                    var (cos, sin) = InnerRingAngles[i];
                    ix = (int)(centerX + cos * innerR);
                    iy = (int)(centerY + sin * innerR);
                    if ((uint)ix < (uint)pixelWidth && (uint)iy < (uint)pixelHeight)
                    {
                        total += 1f - brightness[iy * pixelWidth + ix];
                        count++;
                    }
                }

                // Outer ring (8 points at radius)
                for (var i = 0; i < 8; i++)
                {
                    var (cos, sin) = OuterRingAngles[i];
                    ix = (int)(centerX + cos * radius);
                    iy = (int)(centerY + sin * radius);
                    if ((uint)ix < (uint)pixelWidth && (uint)iy < (uint)pixelHeight)
                    {
                        total += 1f - brightness[iy * pixelWidth + ix];
                        count++;
                    }
                }

                // Coverage: 0 = white/empty, 1 = black/filled
                target8[dotIdx] = count > 0 ? total / count : 0f;
            }
        }
    }

    /// <summary>
    ///     Compute braille character directly from binary (post-dithered) brightness data.
    ///     Reads exactly 8 pixels (one per dot position) instead of 104 concentric ring samples,
    ///     and computes the Unicode braille code directly instead of searching 256 patterns.
    ///     ~10x faster than SampleBrailleCell + FindBestMatch for post-dithered data.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static char ComputeBrailleCodeDirect(float[] brightness, int pixelWidth, int pixelHeight,
        int px, int py, bool invertMode, float threshold)
    {
        // Braille dot bits indexed by [row * 2 + col]:
        // Row 0: 0x01, 0x08   Row 1: 0x02, 0x10
        // Row 2: 0x04, 0x20   Row 3: 0x40, 0x80
        var code = 0;

        // Unrolled 4 rows × 2 cols for maximum throughput
        // Row 0
        if ((uint)py < (uint)pixelHeight)
        {
            var rowOff = py * pixelWidth;
            if ((uint)px < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px];
                if (invertMode ? b > threshold : b < threshold) code |= 0x01;
            }

            if ((uint)(px + 1) < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px + 1];
                if (invertMode ? b > threshold : b < threshold) code |= 0x08;
            }
        }

        // Row 1
        if ((uint)(py + 1) < (uint)pixelHeight)
        {
            var rowOff = (py + 1) * pixelWidth;
            if ((uint)px < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px];
                if (invertMode ? b > threshold : b < threshold) code |= 0x02;
            }

            if ((uint)(px + 1) < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px + 1];
                if (invertMode ? b > threshold : b < threshold) code |= 0x10;
            }
        }

        // Row 2
        if ((uint)(py + 2) < (uint)pixelHeight)
        {
            var rowOff = (py + 2) * pixelWidth;
            if ((uint)px < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px];
                if (invertMode ? b > threshold : b < threshold) code |= 0x04;
            }

            if ((uint)(px + 1) < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px + 1];
                if (invertMode ? b > threshold : b < threshold) code |= 0x20;
            }
        }

        // Row 3
        if ((uint)(py + 3) < (uint)pixelHeight)
        {
            var rowOff = (py + 3) * pixelWidth;
            if ((uint)px < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px];
                if (invertMode ? b > threshold : b < threshold) code |= 0x40;
            }

            if ((uint)(px + 1) < (uint)pixelWidth)
            {
                var b = brightness[rowOff + px + 1];
                if (invertMode ? b > threshold : b < threshold) code |= 0x80;
            }
        }

        return (char)(BrailleBase + code);
    }

    /// <summary>
    ///     Average the colors of the pixels where this cell's dots are actually displayed.
    ///     Averaging all 8 cell pixels (ON + OFF) muddies dot colors — dark background
    ///     pixels drag bright dot colors toward black, producing the flat "blocky" look.
    ///     The dot pattern is decoded from the braille character itself, so it works for
    ///     both dithered (binary) and ring-sampled (continuous) paths.
    ///     Empty cells fall back to the full-cell average; their glyph is blank so the
    ///     color is only a placeholder (the caller may turn near-black blanks into spaces).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte r, byte g, byte b) CollectDotColor(
        char brailleChar, int px, int py, Rgba32[] colors, int pixelWidth, int pixelHeight, out Rgba32 mean)
    {
        var bits = brailleChar - BrailleBase;

        int dotR = 0, dotG = 0, dotB = 0, dotCount = 0;
        int allR = 0, allG = 0, allB = 0, allCount = 0;

        for (var dy = 0; dy < 4; dy++)
        {
            var imgY = py + dy;
            if (imgY >= pixelHeight) continue;
            var rowOffset = imgY * pixelWidth;

            for (var dx = 0; dx < 2; dx++)
            {
                var imgX = px + dx;
                if (imgX >= pixelWidth) continue;

                var c = colors[rowOffset + imgX];
                allR += c.R;
                allG += c.G;
                allB += c.B;
                allCount++;

                // The bottom row holds dots 7 and 8, after both three-dot columns.
                var dotBit = dy == 3 ? 64 << dx : 1 << (dy + dx * 3);
                if ((bits & dotBit) == 0) continue;

                dotR += c.R;
                dotG += c.G;
                dotB += c.B;
                dotCount++;
            }
        }

        mean = allCount == 0 ? default : new Rgba32((byte)(allR / allCount),
            (byte)(allG / allCount), (byte)(allB / allCount), 255);
        if (dotCount > 0)
            return ((byte)(dotR / dotCount), (byte)(dotG / dotCount), (byte)(dotB / dotCount));
        return (mean.R, mean.G, mean.B);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Return pooled buffers
        if (_brightnessBuffer != null)
        {
            ArrayPool<float>.Shared.Return(_brightnessBuffer);
            _brightnessBuffer = null;
        }

        if (_colorsBuffer != null)
        {
            ArrayPool<Rgba32>.Shared.Return(_colorsBuffer);
            _colorsBuffer = null;
        }

        if (_ditheringBuffer != null)
        {
            ArrayPool<float>.Shared.Return(_ditheringBuffer);
            _ditheringBuffer = null;
        }

        GC.SuppressFinalize(this);
    }

    private static string[] InitGreyscaleEscapes()
    {
        var escapes = new string[256];
        for (var i = 0; i < 256; i++)
            escapes[i] = $"\x1b[38;2;{i};{i};{i}m";
        return escapes;
    }

    /// <summary>
    ///     Render an image file to braille string
    /// </summary>
    public string RenderFile(string filePath)
    {
        using var image = PixelImage.Load(filePath);
        return RenderImage(image);
    }

    /// <summary>
    ///     Render an image to cell data array for delta rendering.
    ///     This is more efficient for video playback as it enables
    ///     only updating changed cells.
    /// </summary>
    public CellData[,] RenderToCells(PixelImage image)
    {
        var (pixelWidth, pixelHeight) = CalculateBrailleDimensions(image.Width, image.Height);
        using var resized = image.Resized(pixelWidth, pixelHeight);
        var (brightness, colors) = PrecomputePixelData(resized);
        if (DualEnabled) return FitDualCells(colors, pixelWidth, pixelHeight);

        if (!_options.DisableBrailleDithering)
        {
            if (UseOrderedColor)
                ApplyOrderedDither(brightness, pixelWidth, pixelHeight);
            else
                brightness = DiffuseBrightness(brightness, pixelWidth, pixelHeight, 0.5f);
        }
        return FitSingleCells(brightness, colors, pixelWidth, pixelHeight, !_options.DisableBrailleDithering);
    }

    private CellData[,] FitSingleCells(float[] brightness, Rgba32[] colors, int width, int height, bool binary)
    {
        var cells = new CellData[height / 4, width / 2];
        var step = _options.ColorCount is > 0 ? ColorHelper.GetQuantizationStep(_options) : 1;
        void RenderRow(int row)
        {
            Span<float> target = stackalloc float[8];
            var py = row * 4;
            for (var x = 0; x < width / 2; x++)
            {
                var px = x * 2;
                char character;
                if (binary)
                    character = ComputeBrailleCodeDirect(brightness, width, height, px, py, _options.Invert, 0.5f);
                else
                {
                    SampleBrailleCell(brightness, width, height, px, py, target);
                    if (_options.Invert)
                        for (var i = 0; i < target.Length; i++) target[i] = 1 - target[i];
                    character = _brailleMap.FindBestMatch(target);
                }

                var (r, g, b) = CollectDotColor(character, px, py, colors, width, height, out var mean);
                if (CompensateDots)
                {
                    cells[row, x] = FitDitheredCell(character, r, g, b, mean, step);
                    continue;
                }
                var color = ColorHelper.QuantizeColor(BoostBrailleColor(r, g, b, _options.Gamma), step);
                cells[row, x] = new CellData(character, color.R, color.G, color.B);
            }
        }

        if (_options.UseParallelProcessing && height > 16)
            Parallel.For(0, height / 4, RenderRow);
        else
            for (var row = 0; row < height / 4; row++) RenderRow(row);
        return cells;
    }

    /// <summary>
    ///     Render an image with delta optimization - only outputs changed cells.
    ///     Much more efficient for video/animation playback where most cells don't change.
    /// </summary>
    /// <param name="image">Image to render</param>
    /// <param name="previousCells">Previous frame's cells (null for first frame)</param>
    /// <param name="colorThreshold">Color difference threshold for considering a cell unchanged (0-255)</param>
    /// <returns>Tuple of (ANSI output string, current frame's cells for next comparison)</returns>
    public (string output, CellData[,] cells) RenderWithDelta(
        PixelImage image,
        CellData[,]? previousCells,
        int colorThreshold = RenderOptions.DefaultColorStabilityThreshold)
    {
        var cells = RenderToCells(image);
        var height = cells.GetLength(0);
        var width = cells.GetLength(1);

        // First frame or dimension change - full redraw
        if (previousCells == null ||
            previousCells.GetLength(0) != height ||
            previousCells.GetLength(1) != width)
            return (RenderCellsToString(cells), cells);

        // Delta render - only output changed cells
        // Optimized: batch consecutive changed cells on same row with same color
        // Pre-size for ~20% cell change rate (cursor pos + color + char per changed cell)
        var sb = new StringBuilder(width * height * 5);
        CellData last = default;
        var hasColor = false;

        for (var y = 0; y < height; y++)
        {
            var x = 0;
            while (x < width)
            {
                var current = cells[y, x];
                var previous = previousCells[y, x];

                // Skip if cell hasn't changed (with threshold tolerance)
                if (current.IsSimilar(previous, colorThreshold))
                {
                    // Compare the next frame with what the terminal actually displays.
                    cells[y, x] = previous;
                    x++;
                    continue;
                }


                // Position cursor at this cell (1-indexed)
                sb.Append("\x1b[");
                sb.Append(y + 1);
                sb.Append(';');
                sb.Append(x + 1);
                sb.Append('H');

                // Output color if needed
                if (_options.UseColor || _options.UseGreyscaleAnsi)
                {
                    if (!hasColor || !SameColors(current, last))
                    {
                        AppendCellColors(sb, current);
                        last = current;
                        hasColor = true;
                    }

                    // Batch consecutive changed cells with same color on this row
                    sb.Append(current.Character);
                    x++;

                    while (x < width)
                    {
                        var nextCurrent = cells[y, x];
                        var nextPrevious = previousCells[y, x];

                        // Stop if cell unchanged or different color
                        if (nextCurrent.IsSimilar(nextPrevious, colorThreshold) ||
                            !SameColors(nextCurrent, last))
                            break;

                        sb.Append(nextCurrent.Character);
                        x++;
                    }
                }
                else
                {
                    sb.Append(current.Character);
                    x++;
                }
            }
        }

        // Reset color at end
        if (hasColor)
            sb.Append("\x1b[0m");

        return (sb.ToString(), cells);
    }

    /// <summary>
    ///     Convert cell array to full ANSI string (for first frame or full redraw).
    ///     Uses run-length encoding for consecutive same-color cells.
    /// </summary>
    private string RenderCellsToString(CellData[,] cells, bool home = true)
    {
        var height = cells.GetLength(0);
        var width = cells.GetLength(1);
        var sb = new StringBuilder(width * height * 15); // Reduced estimate due to RLE

        if (home) sb.Append("\x1b[H");

        for (var y = 0; y < height; y++)
        {
            var x = 0;
            while (x < width)
            {
                var cell = cells[y, x];

                if (_options.UseColor || _options.UseGreyscaleAnsi)
                {
                    // Append color code
                    AppendCellColors(sb, cell);

                    // Run-length encode: collect consecutive cells with same color
                    while (x < width && SameColors(cells[y, x], cell))
                    {
                        sb.Append(cells[y, x].Character);
                        x++;
                    }
                }
                else
                {
                    sb.Append(cell.Character);
                    x++;
                }
            }

            if (y < height - 1)
            {
                if (_options.UseColor || _options.UseGreyscaleAnsi) sb.Append("\x1b[0m");
                sb.AppendLine();
            }
        }

        if (_options.UseColor || _options.UseGreyscaleAnsi) sb.Append("\x1b[0m");
        return sb.ToString();
    }

    /// <summary>
    ///     Append ANSI color code efficiently, using pre-computed greyscale when possible.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendColorCode(StringBuilder sb, byte r, byte g, byte b,
        ColorDepth depth = ColorDepth.TrueColor, bool greyscale = false)
    {
        // Greyscale ANSI: convert to brightness and use 256-color grey ramp
        if (greyscale)
        {
            var brightness = (byte)(0.299f * r + 0.587f * g + 0.114f * b);
            AnsiCodes.AppendForegroundGrey256(sb, brightness);
            return;
        }

        if (depth != ColorDepth.TrueColor)
        {
            AnsiCodes.AppendForegroundAdaptive(sb, r, g, b, depth);
            return;
        }

        // Use pre-computed escape for greyscale colors
        if (r == g && g == b)
        {
            sb.Append(GreyscaleEscapes[r]);
        }
        else
        {
            // Manual append is faster than string interpolation
            sb.Append("\x1b[38;2;");
            sb.Append(r);
            sb.Append(';');
            sb.Append(g);
            sb.Append(';');
            sb.Append(b);
            sb.Append('m');
        }
    }

    /// <summary>
    ///     Render an image to braille string
    /// </summary>
    public string RenderImage(PixelImage image) => RenderCellsToString(RenderToCells(image), home: false);

    /// <summary>
    ///     EXPERIMENTAL: Generate multiple braille frames with different brightness thresholds
    ///     for temporal super-resolution (perceptual interlacing).
    ///     Each frame uses a slightly different dithering threshold; when played
    ///     rapidly, the human visual system integrates the frames and perceives
    ///     more tonal detail than any single frame can display.
    ///     Known issues: playback produces black bars due to clearing bugs in BrailleInterlacePlayer.
    /// </summary>
    public List<BrailleFrame> RenderInterlaceFrames(PixelImage image)
    {
        if (DualEnabled) return [new BrailleFrame(RenderImage(image), (int)(1000 / Math.Max(1, _options.InterlaceFps)))];
        var frameCount = Math.Clamp(_options.InterlaceFrameCount, 2, 8);
        var spread = Math.Clamp(_options.InterlaceSpread, 0.01f, 0.2f);
        // Delay per subframe: distribute one visible frame period across N subframes
        var delayMs = Math.Max(1, (int)(1000f / (_options.InterlaceFps * frameCount)));

        // Shared computation: resize and pixel data (expensive, done once)
        var (pixelWidth, pixelHeight) = CalculateBrailleDimensions(image.Width, image.Height);
        using var resized = image.Resized(pixelWidth, pixelHeight);
        var (baseBrightness, colors) = PrecomputePixelData(resized);

        const float baseThreshold = 0.5f;
        var frames = new List<BrailleFrame>(frameCount);

        for (var f = 0; f < frameCount; f++)
        {
            // Spread thresholds evenly around the base.
            // For 4 frames: biases are [-0.5, -0.167, +0.167, +0.5] * spread
            var bias = spread * ((float)f / Math.Max(1, frameCount - 1) - 0.5f);
            var threshold = Math.Clamp(baseThreshold + bias, 0.01f, 0.99f);

            // Diffuse using a different threshold for each subframe
            var dithered = DiffuseBrightness(baseBrightness, pixelWidth, pixelHeight, threshold);

            // Render to braille string using post-dithered binary data
            var cells = FitSingleCells(dithered, colors, pixelWidth, pixelHeight, binary: true);
            var content = RenderCellsToString(cells, home: false);
            frames.Add(new BrailleFrame(content, delayMs));
        }

        return frames;
    }

    // A fixed 8x8 Bayer screen keeps unchanged pixels stable as nearby parts of a video move.
    // Peak RGB preserves saturated hues. Compensated cells need less coverage in shadows.
    private bool UseOrderedColor => _options.Invert && !_options.DisableBrailleDithering &&
        (_options.UseColor || _options.UseGreyscaleAnsi) && !DualEnabled;

    private static readonly float[] Coverage = Enumerable.Range(0, 256)
        .Select(i => MathF.Pow(i / 255f, 0.35f)).ToArray();

    private static readonly float[] ColorCoverage = Enumerable.Range(0, 256)
        .Select(i => MathF.Pow(i / 255f, 0.85f)).ToArray();

    private static void ApplyOrderedDither(float[] brightness, int width, int height)
    {
        ReadOnlySpan<byte> bayer =
        [
             0,48,12,60, 3,51,15,63,
            32,16,44,28,35,19,47,31,
             8,56, 4,52,11,59, 7,55,
            40,24,36,20,43,27,39,23,
             2,50,14,62, 1,49,13,61,
            34,18,46,30,33,17,45,29,
            10,58, 6,54, 9,57, 5,53,
            42,26,38,22,41,25,37,21
        ];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = y * width + x;
            brightness[i] = brightness[i] > (bayer[(y & 7) * 8 + (x & 7)] + 0.5f) / 64 ? 1 : 0;
        }
    }

    private bool DualEnabled => _options.UseDualColor && _options.UseColor;

    private static bool SameColors(CellData a, CellData b) =>
        a.R == b.R && a.G == b.G && a.B == b.B &&
        a.BgR == b.BgR && a.BgG == b.BgG && a.BgB == b.BgB;

    private void AppendCellColors(StringBuilder sb, CellData cell)
    {
        if (DualEnabled || CompensateDots)
            AnsiCodes.AppendForegroundAndBackgroundAdaptive(sb,
                new Rgba32(cell.R, cell.G, cell.B, 255), new Rgba32(cell.BgR, cell.BgG, cell.BgB, 255),
                _options.ColorDepth);
        else
            AppendColorCode(sb, cell.R, cell.G, cell.B, _options.ColorDepth, _options.UseGreyscaleAnsi);
    }

    // A full ⣿ covers about 16–23% of a cell in common Mac fonts. Treat
    // each set bit as one eighth of that ink area, not one eighth of a block.
    private const float FullGlyphInk = 0.20f;
    private bool CompensateDots => UseOrderedColor && _options.UseColor;

    private static Rgba32 ScaleRgb(Rgba32 color, float scale)
    {
        byte Scale(byte c) => (byte)Math.Clamp(MathF.Round(c * scale), 0, 255);
        return new Rgba32(Scale(color.R), Scale(color.G), Scale(color.B), 255);
    }

    private CellData FitDitheredCell(char glyph, byte r, byte g, byte b, Rgba32 mean, int step)
    {
        var ink = BitOperations.PopCount((uint)(glyph - BrailleBase)) * (FullGlyphInk / 8);
        var target = BoostBrailleColor(mean.R, mean.G, mean.B, _options.Gamma);
        var dots = BoostBrailleColor(r, g, b, _options.Gamma);
        var peak = Math.Max(dots.R, Math.Max(dots.G, dots.B));
        // Reserve contrast for the dots without clipping individual color channels.
        var fg = ColorHelper.QuantizeColor(ScaleRgb(dots, Math.Min(1.8f, 255f / Math.Max(1, (int)peak))), step);
        // Approximate linear light with squared channel values. Supply only the
        // residual through the gaps, including when the dots reach full intensity.
        byte Fill(byte wanted, byte dot) => (byte)MathF.Round(MathF.Sqrt(
            Math.Max(0, wanted * wanted - ink * dot * dot) / (1 - ink)));
        var bg = ColorHelper.QuantizeColor(new Rgba32(Fill(target.R, fg.R), Fill(target.G, fg.G),
            Fill(target.B, fg.B), 255), step);
        return new CellData(glyph, fg.R, fg.G, fg.B, bg.R, bg.G, bg.B);
    }

    private static void EnhanceDualContrast(ref Rgba32 fg, ref Rgba32 bg, int mask)
    {
        var light = 255 * BrightnessHelper.GetBrightness(fg);
        var dark = 255 * BrightnessHelper.GetBrightness(bg);
        var difference = light - dark;
        if (difference <= 6) return; // Avoid amplifying near-flat video noise.

        var fraction = BitOperations.PopCount((uint)mask) / 8f;
        var target = dark + fraction * difference;
        var limit = MathF.Sqrt(dark * dark + (target * target - dark * dark) / (fraction * FullGlyphInk));
        var boost = Math.Min(2 * (difference - 6), Math.Max(0, limit - light));
        var headroom = 255f / Math.Max(fg.R, Math.Max(fg.G, fg.B));
        var scale = Math.Min(headroom, 1 + boost / light);
        fg = ScaleRgb(fg, scale);

        // With saturated highlights, separate the dots slightly from their
        // surround. Bound the reduction so bright areas retain their tone.
        var missing = boost - light * (scale - 1);
        if (missing > 0 && dark > 0)
            bg = ScaleRgb(bg, 1 - Math.Min(0.08f, Math.Min(6, missing * 0.05f) / dark));
    }

    private CellData[,] FitDualCells(Rgba32[] colors, int width, int height)
    {
        var cells = new CellData[height / 4, width / 2];
        var step = _options.ColorCount is > 0 ? ColorHelper.GetQuantizationStep(_options) : 1;
        var strategy = _options.DualColorStrategy?.ToLowerInvariant();
        void RenderRow(int row)
        {
            for (var x = 0; x < width / 2; x++)
                cells[row, x] = FitDualCell(colors, row * 4 * width + x * 2, width, step, strategy);
        }
        if (_options.UseParallelProcessing && height > 16)
            Parallel.For(0, height / 4, RenderRow);
        else
            for (var row = 0; row < height / 4; row++) RenderRow(row);
        return cells;
    }

    // Each mask and its complement describe the same two-color reconstruction.
    // Keep dot 8 in the second group and test all 127 nonempty partitions. For a
    // fixed mask the optimal colors are its two means. Maximizing between-group
    // variance minimizes the total squared RGB error, including isoluminant edges.
    private CellData FitDualCell(Rgba32[] colors, int start, int stride, int step, string? strategy)
    {
        ReadOnlySpan<int> offsets = [0, stride, 2 * stride, 1, stride + 1, 2 * stride + 1, 3 * stride, 3 * stride + 1];
        Span<Vector3> samples = stackalloc Vector3[8];
        var total = Vector3.Zero;
        var flat = true;
        for (var i = 0; i < 8; i++)
        {
            var color = colors[start + offsets[i]];
            samples[i] = new Vector3(color.R, color.G, color.B);
            flat &= samples[i] == samples[0];
            total += samples[i];
        }

        var mask = 0;
        var first = samples[0];
        var second = first;
        if (!flat)
        {
            Span<Vector3> sums = stackalloc Vector3[128];
            sums[0] = Vector3.Zero;
            var best = -1f;
            for (var bits = 1; bits < 128; bits++)
            {
                var count = BitOperations.PopCount((uint)bits);
                var sum = sums[bits & (bits - 1)] + samples[BitOperations.TrailingZeroCount((uint)bits)];
                sums[bits] = sum;
                var score = (8 * sum - count * total).LengthSquared() / (count * (8 - count));
                if (score <= best) continue;
                best = score;
                mask = bits;
            }

            var n = BitOperations.PopCount((uint)mask);
            first = sums[mask] / n;
            second = (total - sums[mask]) / (8 - n);
            var axis = strategy == "warmcool" ? new Vector3(1, 0.5f, -1) : new Vector3(0.299f, 0.587f, 0.114f);
            if ((Vector3.Dot(first - second, axis) >= 0) != _options.Invert)
            {
                (first, second) = (second, first);
                mask ^= 255;
            }
        }

        static Rgba32 Mean(Vector3 value) => new((byte)MathF.Round(value.X),
            (byte)MathF.Round(value.Y), (byte)MathF.Round(value.Z), 255);
        var fg = Mean(first);
        var bg = Mean(second);
        if (!flat && strategy is "complement" or "saturate")
        {
            var pair = strategy == "complement"
                ? ApplyComplementStrategy(fg.R, fg.G, fg.B, bg.R, bg.G, bg.B)
                : ApplySaturateStrategy(fg.R, fg.G, fg.B, bg.R, bg.G, bg.B);
            fg = new Rgba32(pair.fgR, pair.fgG, pair.fgB, 255);
            bg = new Rgba32(pair.bgR, pair.bgG, pair.bgB, 255);
        }
        fg = ColorHelper.ApplyGamma(fg, _options.Gamma);
        bg = ColorHelper.ApplyGamma(bg, _options.Gamma);
        if (!flat && _options.Invert && strategy is null or "value")
            EnhanceDualContrast(ref fg, ref bg, mask);
        fg = ColorHelper.QuantizeColor(fg, step);
        bg = ColorHelper.QuantizeColor(bg, step);
        return new CellData((char)(BrailleBase + mask), fg.R, fg.G, fg.B, bg.R, bg.G, bg.B);
    }

    private static (byte fgR, byte fgG, byte fgB, byte bgR, byte bgG, byte bgB) ApplyComplementStrategy(
        byte fgR, byte fgG, byte fgB, byte _, byte __, byte ___)
    {
        RgbToHsl(fgR, fgG, fgB, out var h, out var s, out var l);
        h = (h + 0.5f) % 1.0f;
        var (bgR, bgG, bgB) = HslToRgb(h, s, l * 0.3f);
        return (fgR, fgG, fgB, bgR, bgG, bgB);
    }

    private static (byte fgR, byte fgG, byte fgB, byte bgR, byte bgG, byte bgB) ApplySaturateStrategy(
        byte fgR, byte fgG, byte fgB, byte bgR, byte bgG, byte bgB)
    {
        RgbToHsl(fgR, fgG, fgB, out var fgH, out var fgS, out var fgL);
        fgS = MathF.Min(1.0f, fgS * 1.3f);
        var (satFgR, satFgG, satFgB) = HslToRgb(fgH, fgS, fgL);

        RgbToHsl(bgR, bgG, bgB, out var bgH, out var bgS, out var bgL);
        bgS *= 0.4f;
        var (desatBgR, desatBgG, desatBgB) = HslToRgb(bgH, bgS, bgL);

        return (satFgR, satFgG, satFgB, desatBgR, desatBgG, desatBgB);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RgbToHsl(byte r, byte g, byte b, out float h, out float s, out float l)
    {
        var rf = r / 255f;
        var gf = g / 255f;
        var bf = b / 255f;

        var max = MathF.Max(rf, MathF.Max(gf, bf));
        var min = MathF.Min(rf, MathF.Min(gf, bf));
        l = (max + min) / 2f;

        if (max == min) { h = s = 0f; return; }

        var d = max - min;
        s = l > 0.5f ? d / (2f - max - min) : d / (max + min);

        if (max == rf) h = ((gf - bf) / d + (gf < bf ? 6f : 0f)) / 6f;
        else if (max == gf) h = ((bf - rf) / d + 2f) / 6f;
        else h = ((rf - gf) / d + 4f) / 6f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte r, byte g, byte b) HslToRgb(float h, float s, float l)
    {
        if (s == 0f) { var g = (byte)(l * 255f); return (g, g, g); }

        float HueToRgb(float p, float q, float t)
        {
            if (t < 0f) t += 1f;
            if (t > 1f) t -= 1f;
            if (t < 1f / 6f) return p + (q - p) * 6f * t;
            if (t < 1f / 2f) return q;
            if (t < 2f / 3f) return p + (q - p) * (2f / 3f - t) * 6f;
            return p;
        }

        var q = l < 0.5f ? l * (1f + s) : l + s - l * s;
        var p = 2f * l - q;
        return ((byte)(HueToRgb(p, q, h + 1f / 3f) * 255f),
                (byte)(HueToRgb(p, q, h) * 255f),
                (byte)(HueToRgb(p, q, h - 1f / 3f) * 255f));
    }

    /// <summary>
    ///     Pre-compute brightness and color data for all pixels.
    ///     This is faster than individual pixel access during rendering.
    ///     Applies color quantization if ColorCount is set.
    ///     Uses ArrayPool for buffer reuse to reduce GC pressure during video playback.
    /// </summary>
    private (float[] brightness, Rgba32[] colors) PrecomputePixelData(PixelImage image)
    {
        var width = image.Width;
        var height = image.Height;
        var totalPixels = width * height;

        // Reuse or allocate buffers from ArrayPool
        if (_brightnessBuffer == null || _lastBufferSize < totalPixels)
        {
            // Return old buffers if they exist
            if (_brightnessBuffer != null)
                ArrayPool<float>.Shared.Return(_brightnessBuffer);
            if (_colorsBuffer != null)
                ArrayPool<Rgba32>.Shared.Return(_colorsBuffer);

            _brightnessBuffer = ArrayPool<float>.Shared.Rent(totalPixels);
            _colorsBuffer = ArrayPool<Rgba32>.Shared.Rent(totalPixels);
            _lastBufferSize = totalPixels;
        }

        // These are guaranteed non-null after the if block above
        var brightness = _brightnessBuffer!;
        var colors = _colorsBuffer!;

        var ordered = UseOrderedColor;
        var coverage = CompensateDots ? ColorCoverage : Coverage;
        var dark = _options.Invert ? _options.DarkTerminalBrightnessThreshold : null;
        var light = !_options.Invert ? _options.LightTerminalBrightnessThreshold : null;

        // Terminal background for alpha compositing — avoids black edge artifacts on light terminals
        var termBg = _options.TerminalBackground;
        var termBgR = termBg?.R ?? 0;
        var termBgG = termBg?.G ?? 0;
        var termBgB = termBg?.B ?? 0;


        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                var rowOffset = y * width;
                for (var x = 0; x < row.Length; x++)
                {
                    var pixel = row[x];

                    // Composite semi-transparent pixels against terminal background.
                    // Without this, alpha < 255 pixels bleed black on light terminals.
                    if (pixel.A < 255)
                    {
                        var a = pixel.A / 255f;
                        var ia = 1f - a;
                        pixel = new Rgba32(
                            (byte)(pixel.R * a + termBgR * ia),
                            (byte)(pixel.G * a + termBgG * ia),
                            (byte)(pixel.B * a + termBgB * ia),
                            255);
                    }

                    var luma = BrightnessHelper.GetBrightness(pixel);
                    if (BrightnessHelper.ShouldSkipColor(luma, dark, light))
                    {
                        var background = _options.Invert ? (byte)0 : (byte)255;
                        pixel = new Rgba32(background, background, background, 255);
                        luma = background / 255f;
                    }
                    if (_options.UseGreyscaleAnsi && !_options.UseColor)
                        pixel = ColorHelper.ToGreyscale(pixel);
                    brightness[rowOffset + x] = ordered
                        ? coverage[Math.Max(pixel.R, Math.Max(pixel.G, pixel.B))]
                        : luma;
                    colors[rowOffset + x] = pixel;
                }
            }
        });

        return (brightness, colors);
    }

    // Scale all three channels together so gamma changes brightness without shifting hue.
    private static Rgba32 BoostBrailleColor(byte r, byte g, byte b, float gamma)
    {
        var peak = Math.Max(r, Math.Max(g, b));
        if (peak == 0 || gamma == 1f) return new Rgba32(r, g, b, 255);
        var scale = MathF.Pow(peak / 255f, gamma - 1);
        byte Scale(byte c) => (byte)Math.Clamp(MathF.Round(c * scale), 0, 255);
        return new Rgba32(Scale(r), Scale(g), Scale(b), 255);
    }

    // Serpentine Floyd-Steinberg. Propagate the entire residual in the interior
    // and mirror the stencil on odd rows to avoid directional streaks.
    private float[] DiffuseBrightness(float[] brightness, int width, int height, float threshold)
    {
        var length = width * height;
        if (_ditheringBuffer == null || _ditheringBuffer.Length < length)
        {
            if (_ditheringBuffer != null) ArrayPool<float>.Shared.Return(_ditheringBuffer);
            _ditheringBuffer = ArrayPool<float>.Shared.Rent(length);
        }
        var result = _ditheringBuffer;
        brightness.AsSpan(0, length).CopyTo(result);
        for (var y = 0; y < height; y++)
        {
            var direction = (y & 1) == 0 ? 1 : -1;
            for (var x = direction == 1 ? 0 : width - 1; (uint)x < (uint)width; x += direction)
            {
                var i = y * width + x;
                var old = result[i];
                result[i] = old >= threshold ? 1f : 0f;
                var error = (old - result[i]) / 16f;
                var forward = (uint)(x + direction) < (uint)width;
                if (forward) result[i + direction] += error * 7;
                if (y + 1 == height) continue;
                if ((uint)(x - direction) < (uint)width) result[i + width - direction] += error * 3;
                result[i + width] += error * 5;
                if (forward) result[i + width + direction] += error;
            }
        }
        return result;
    }

    /// <summary>
    ///     Render a file to a BrailleFrame.
    /// </summary>
    public BrailleFrame RenderFileToFrame(string filePath)
    {
        return new BrailleFrame(RenderFile(filePath), 0);
    }

    /// <summary>
    ///     Render an image to a BrailleFrame.
    /// </summary>
    public BrailleFrame RenderImageToFrame(PixelImage image)
    {
        return new BrailleFrame(RenderImage(image), 0);
    }

    /// <summary>
    ///     Render a GIF file to a list of braille frames
    /// </summary>
    public List<BrailleFrame> RenderGif(string filePath)
    {
        using var image = PixelImage.Load(filePath);
        return RenderGifFramesInternal(image);
    }

    /// <summary>
    ///     Render a GIF file to a list of braille frames (for GIF output).
    /// </summary>
    public List<BrailleFrame> RenderGifFrames(string filePath)
    {
        using var image = PixelImage.Load(filePath);
        return RenderGifFramesInternal(image);
    }

    private List<BrailleFrame> RenderGifFramesInternal(PixelImage image)
    {
        var frames = new List<BrailleFrame>();

        for (var i = 0; i < image.Frames.Count; i++)
        {
            if (_options.FrameSampleRate > 1 && i % _options.FrameSampleRate != 0)
                continue;

            using var frameImage = image.CloneFrame(i);
            var content = RenderImage(frameImage);

            var delayMs = FrameTiming.GetFrameDelayMs(image.Frames[i]);
            delayMs = (int)(delayMs / _options.AnimationSpeedMultiplier);

            frames.Add(new BrailleFrame(content, delayMs));
        }

        return frames;
    }

    /// <summary>
    ///     Calculate braille pixel dimensions accounting for CharacterAspectRatio.
    ///     Uses the shared CalculateVisualDimensions method from RenderOptions.
    /// </summary>
    private (int width, int height) CalculateBrailleDimensions(int imageWidth, int imageHeight)
    {
        // Braille: 2 pixels per char width, 4 pixels per char height
        var (width, height) = _options.CalculateVisualDimensions(imageWidth, imageHeight, 2, 4);

        // Ensure dimensions are multiples of 2x4 for braille
        width = width / 2 * 2;
        height = height / 4 * 4;

        return (Math.Max(2, width), Math.Max(4, height));
    }

}

/// <summary>
///     A single frame of braille-rendered content
/// </summary>
public class BrailleFrame : IAnimationFrame
{
    public BrailleFrame(string content, int delayMs)
    {
        Content = content;
        DelayMs = delayMs;
    }

    public string Content { get; }
    public int DelayMs { get; }
}