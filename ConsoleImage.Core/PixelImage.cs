using System.Runtime.InteropServices;
using OneImage;

namespace ConsoleImage.Core;

/// <summary>A straight-alpha RGBA frame. Decoding, drawing and contiguous row access are lazy.</summary>
public sealed class PixelImage : IDisposable
{
    private Image? _source;
    private Canvas? _canvas;
    private IReadOnlyList<ImageFrame>? _animation;
    private Rgba32[]? _pixels;
    public int Width { get; private set; }
    public int Height { get; private set; }

    public PixelImage(int width, int height, Rgba32 background = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        _pixels = new Rgba32[checked(width * height)];
        if (background != default) Array.Fill(_pixels, background);
    }

    public PixelImage(Image source)
    {
        _source = source;
        if (source.FrameCount > 1) _animation = source.Frames;
        Width = source.Width;
        Height = source.Height;
    }

    public static PixelImage Load(string path) => new(Image.Load(path));
    public static PixelImage Load(Stream stream) => new(Image.Load(stream));
    public static async Task<PixelImage> LoadAsync(string path, CancellationToken ct = default)
        => new(await Image.LoadAsync(path, null, ct));

    public static PixelImage LoadPixelData(ReadOnlySpan<byte> bytes, int width, int height)
    {
        var result = new PixelImage(width, height);
        bytes[..checked(width * height * 4)].CopyTo(MemoryMarshal.AsBytes(result.Pixels.AsSpan()));
        return result;
    }

    public IReadOnlyList<ImageFrame> Frames => _animation ?? ToImage().Frames;
    public PixelImage CloneFrame(int index) => new(Frames[index].ToImage());
    public PixelImage Clone() => new(ToImage());

    // Immutable snapshots isolate parallel animation workers from subsequent edits.
    public Image ToImage() => _source ?? _canvas?.Snapshot() ?? Image.FromPixels<Rgba32>(Pixels, Width, Height);

    private Rgba32[] Pixels
    {
        get
        {
            if (_pixels != null) return _pixels;
            ObjectDisposedException.ThrowIf(_canvas == null && _source == null, this);
            _pixels = (_source ?? _canvas!.Snapshot()).ToArray<Rgba32>();
            _source = null;
            _canvas?.Dispose();
            _canvas = null;
            return _pixels;
        }
    }

    public Rgba32 this[int x, int y]
    {
        get => GetRowSpan(y)[x];
        set => GetRowSpan(y)[x] = value;
    }

    public Span<Rgba32> GetRowSpan(int y) => Pixels.AsSpan(checked(y * Width), Width);
    public void ProcessPixelRows(Action<PixelImage> process)
    {
        _ = Pixels;
        process(this);
    }

    public void CopyPixelDataTo(Span<Rgba32> target) => Pixels.AsSpan().CopyTo(target);
    public void CopyPixelDataTo(Span<byte> target) => MemoryMarshal.AsBytes(Pixels.AsSpan()).CopyTo(target);

    public PixelImage Resized(int width, int height, bool edges = false, bool grayscale = false)
    {
        var image = ToImage();
        if (width != Width || height != Height)
            image = image.Resize(width, height, Fit.Stretch, filter: ResamplingFilter.Lanczos3, linear: true);
        if (edges) image = image.DetectEdges();
        if (grayscale) image = image.BlackWhite();
        return new PixelImage(image);
    }

    public void Resize(int width, int height)
    {
        var updated = Resized(width, height);
        Dispose();
        _source = updated._source;
        _animation = updated._animation;
        Width = width;
        Height = height;
    }

    public void Clear(Rgba32 color) => Array.Fill(Pixels, color);

    public void Draw(Action<Canvas> draw)
    {
        _canvas ??= ToImage().ToCanvas();
        _pixels = null;
        _source = null;
        draw(_canvas);
    }

    public void SaveAsPng(string path) => ToImage().Save(path, new SaveOptions { Format = PngFormat.Instance });
    public Task SaveAsPngAsync(string path, CancellationToken ct = default)
        => ToImage().SaveAsync(path, new SaveOptions { Format = PngFormat.Instance }, ct);
    public Task SaveAsPngAsync(Stream stream, CancellationToken ct = default)
        => ToImage().SaveAsync(stream, PngFormat.Instance, null, ct);

    public void Dispose()
    {
        _canvas?.Dispose();
        _canvas = null;
        _source = null;
        _animation = null;
        _pixels = null;
    }
}
