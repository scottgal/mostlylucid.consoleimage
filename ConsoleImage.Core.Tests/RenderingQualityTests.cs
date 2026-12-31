using System.Numerics;
using OneImage;

namespace ConsoleImage.Core.Tests;

public class RenderingQualityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsciiMatchesInkBeforeSelectingGlyph(bool darkTerminal)
    {
        using var renderer = new AsciiRenderer(new RenderOptions
        {
            Width = 2, Height = 1, Invert = darkTerminal, CharacterSet = "W ."
        });
        var paper = darkTerminal ? (byte)0 : (byte)255;
        var ink = (byte)(255 - paper);
        using var image = new PixelImage(12, 12, new Rgba32(paper, paper, paper, 255));
        for (var y = 0; y < 12; y++)
        for (var x = 6; x < 12; x++)
            image[x, y] = new Rgba32(ink, ink, ink, 255);
        var frame = renderer.RenderImage(image);
        Assert.Equal(' ', frame.Characters[0, 0]);
        Assert.Equal('W', frame.Characters[0, 1]);
    }

    [Fact]
    public void AsciiKeepsHorizontalStrokesAtTheirBaseline()
    {
        var map = new CharacterMap(" _-W");
        var dash = map.GetVector('-');
        var underline = map.GetVector('_');
        Assert.True(dash.MiddleLeft + dash.MiddleRight > dash.BottomLeft + dash.BottomRight);
        Assert.True(underline.BottomLeft + underline.BottomRight > underline.MiddleLeft + underline.MiddleRight);
    }

    [Fact]
    public void AsciiGradientsPreserveFillAndRespectCustomCharacters()
    {
        using var image = new PixelImage(480, 12);
        for (var y = 0; y < image.Height; y++)
        for (var x = 0; x < image.Width; x++)
        {
            var value = (byte)(x * 255 / (image.Width - 1));
            image[x, y] = new Rgba32(value, value, value, 255);
        }
        const string alphabet = " .:-+W@";
        using var renderer = new AsciiRenderer(new RenderOptions
        {
            Width = 80, Height = 1, CharacterSet = alphabet, EnableEdgeDirectionChars = true
        });
        var row = renderer.RenderImage(image).Characters.Cast<char>().ToArray();
        Assert.All(row, c => Assert.Contains(c, alphabet));
        Assert.True(row.Distinct().Count() >= 4);
        Assert.Equal(' ', row[0]);
        Assert.NotEqual(' ', row[^1]);
    }

    [Fact]
    public void MatrixBuildsDefaultAlphabetAndRenders()
    {
        using var renderer = new UnifiedRenderer(new RenderOptions { Width = 24, Height = 12 }, RenderMode.Matrix);
        using var image = CalibrationHelper.GenerateCalibrationImage(64);
        var frame = Assert.IsType<MatrixFrame>(renderer.RenderImage(image));
        Assert.False(string.IsNullOrWhiteSpace(frame.Content));
    }

    [Fact]
    public void DownsamplingAveragesLightAndIgnoresTransparentRgb()
    {
        using var source = new PixelImage(2, 1, new Rgba32(255, 255, 255, 255));
        source[0, 0] = new Rgba32(0, 0, 0, 255);
        using var gray = source.Resized(1, 1);
        Assert.InRange(gray[0, 0].R, 186, 189);
        source[0, 0] = new Rgba32(0, 255, 0, 0);
        using var translucent = source.Resized(1, 1);
        Assert.Equal(255, translucent[0, 0].R);
        Assert.InRange(translucent[0, 0].A, 127, 128);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void DualPreservesEqualLuminanceEdgesAndDeltaBackground(bool invert, bool disableDither)
    {
        using var renderer = new BrailleRenderer(new RenderOptions
        {
            Width = 1, Height = 1, UseColor = true, UseDualColor = true, Invert = invert,
            DisableBrailleDithering = disableDither, Gamma = 1
        });
        var red = new Rgba32(255, 0, 0, 255);
        var green = new Rgba32(0, 130, 0, 255);
        using var image = new PixelImage(2, 4, red);
        for (var y = 0; y < 4; y++) image[1, y] = green;
        var full = renderer.RenderImage(image);
        var (first, cells) = renderer.RenderWithDelta(image, null);
        Assert.Equal("\x1b[H" + full, first);
        Assert.Contains(";48;2;", full);
        Assert.Empty(renderer.RenderWithDelta(image, cells).output);
        using var reconstructed = GifWriter.RenderBrailleFrameToImage(new BrailleFrame(full, 100), 0.5f);
        for (var y = 0; y < 4; y++)
        {
            Assert.Equal(red, reconstructed[0, y]);
            Assert.Equal(green, reconstructed[1, y]);
        }
        image.Clear(new Rgba32(50, 50, 50, 255));
        var flat = renderer.RenderWithDelta(image, cells);
        Assert.Contains("48;2;50;50;50", flat.output);
        Assert.Equal(flat.cells[0, 0].R, flat.cells[0, 0].BgR);
    }

    [Fact]
    public void MonochromeRampRetainsToneAcrossBands()
    {
        using var image = new PixelImage(256, 128);
        for (var y = 0; y < 128; y++)
        for (var x = 0; x < 256; x++)
            image[x, y] = new Rgba32((byte)x, (byte)x, (byte)x, 255);
        using var renderer = new BrailleRenderer(new RenderOptions
        {
            Width = 128, Height = 32, MaxWidth = 128, UseColor = false, Invert = true
        });
        var cells = renderer.RenderToCells(image);
        var errors = new double[16];
        for (var y = 0; y < 32; y++)
        for (var x = 0; x < 128; x++)
        {
            var dots = BitOperations.PopCount((uint)(cells[y, x].Character - 0x2800));
            errors[x / 8] += dots * 255 / 8d - (2 * x + 0.5);
        }
        Assert.True(errors.Sum(Math.Abs) / cells.Length < 1);
    }

    [Fact]
    public void SingleColorBottomLeftDotSamplesItsOwnColor()
    {
        using var image = new PixelImage(2, 4, new Rgba32(0, 0, 0, 255));
        image[0, 3] = new Rgba32(0, 0, 255, 255);
        using var renderer = new BrailleRenderer(new RenderOptions { Width = 1, Height = 1 });
        var cell = renderer.RenderToCells(image)[0, 0];
        Assert.Equal('\u2840', cell.Character);
        Assert.Equal(255, cell.B);
        Assert.Equal(0, cell.R);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(48)]
    [InlineData(128)]
    [InlineData(224)]
    public void ColorDitherPreservesToneAcrossOneScreenPeriod(byte value)
    {
        using var image = new PixelImage(8, 8, new Rgba32(value, value, value, 255));
        using var renderer = new BrailleRenderer(new RenderOptions { Width = 4, Height = 2 });
        foreach (var cell in renderer.RenderToCells(image))
        {
            var dots = BitOperations.PopCount((uint)(cell.Character - 0x2800));
            foreach (var fill in new[] { 0.16, 0.23 })
            {
                var area = dots * fill / 8;
                var displayed = Math.Sqrt(area * cell.R * cell.R + (1 - area) * cell.BgR * cell.BgR);
                var target = 255 * Math.Pow(value / 255d, 0.65);
                Assert.InRange(Math.Abs(displayed - target), 0, 10);
            }
        }
    }

    [Theory]
    [InlineData(104, 100)]
    [InlineData(150, 100)]
    [InlineData(255, 200)]
    public void DualSeparatesDetailWithoutAmplifyingFlatNoise(byte bright, byte dark)
    {
        using var renderer = new BrailleRenderer(new RenderOptions
        {
            Width = 1, Height = 1, Gamma = 1, UseDualColor = true
        });
        using var image = new PixelImage(2, 4, new Rgba32(dark, dark, dark, 255));
        for (var y = 0; y < 4; y++) image[0, y] = new Rgba32(bright, bright, bright, 255);
        var cell = renderer.RenderToCells(image)[0, 0];
        Assert.Equal('⡇', cell.Character);
        if (bright - dark <= 6)
        {
            Assert.Equal(bright, cell.R);
            Assert.Equal(dark, cell.BgR);
        }
        else
        {
            Assert.True(cell.R - cell.BgR > bright - dark);
            Assert.InRange((int)cell.BgR, dark - 6, dark);
        }
    }

    [Fact]
    public void DeltaAccumulatesSmallChangesAgainstDisplayedColor()
    {
        using var renderer = new BrailleRenderer(new RenderOptions
        {
            Width = 1, Height = 1, UseDualColor = true, Gamma = 1, EnableTemporalStability = true
        });
        using var image = new PixelImage(2, 4, new Rgba32(50, 50, 50, 255));
        var initial = renderer.RenderWithDelta(image, null);
        image.Clear(new Rgba32(53, 53, 53, 255));
        var skipped = renderer.RenderWithDelta(image, initial.cells);
        Assert.Empty(skipped.output);
        image.Clear(new Rgba32(56, 56, 56, 255));
        var updated = renderer.RenderWithDelta(image, skipped.cells);
        Assert.Contains("48;2;56;56;56", updated.output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullAndDeltaFramesShareTheSameDotPattern(bool disableDither)
    {
        using var image = CalibrationHelper.GenerateCalibrationImage(64);
        using var renderer = new BrailleRenderer(new RenderOptions
        {
            Width = 32, Height = 16, DisableBrailleDithering = disableDither
        });
        Assert.Equal("\x1b[H" + renderer.RenderImage(image), renderer.RenderWithDelta(image, null).output);
    }

    [Theory]
    [InlineData("gif")]
    [InlineData("webp")]
    public void AnimationRoundTripPreservesDelaysAndFrameOwnership(string extension)
    {
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.{extension}");
        try
        {
            var animation = new AnimationBuilder(8, 8, 0);
            using (var frame = new PixelImage(8, 8, new Rgba32(250, 0, 0, 255)))
            {
                animation.Add(frame, 70);
                frame.Clear(new Rgba32(0, 0, 240, 255));
                animation.Add(frame, 130);
            }
            if (extension == "gif") animation.SaveGif(file);
            else animation.SaveWebP(file, 90);
            using var decoded = PixelImage.Load(file);
            Assert.Collection(decoded.Frames, f => Assert.Equal(70, FrameTiming.GetFrameDelayMs(f)),
                f => Assert.Equal(130, FrameTiming.GetFrameDelayMs(f)));
            using var first = decoded.CloneFrame(0);
            using var last = decoded.CloneFrame(1);
            Assert.True(first[0, 0].R > 220);
            Assert.True(last[0, 0].B > 220);
        }
        finally { File.Delete(file); }
    }
}
