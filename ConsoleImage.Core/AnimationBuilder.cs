using System.Buffers.Binary;
using OneImage;

namespace ConsoleImage.Core;

/// <summary>Collect immutable frame snapshots and their presentation durations.</summary>
public sealed class AnimationBuilder(int width, int height, int loopCount)
{
    private readonly List<Image> _frames = [];
    private readonly List<int> _delays = [];

    public void Add(PixelImage frame, int delayMs)
    {
        var image = frame.ToImage().Frames[0].ToImage();
        if (image.Width != width || image.Height != height)
            image = image.Resize(width, height, Fit.Stretch, filter: ResamplingFilter.Lanczos3);
        _frames.Add(image);
        _delays.Add(Math.Max(0, delayMs));
    }

    public void SaveGif(string path, int maxColors = 256, CancellationToken ct = default)
        => Save(path, new SaveOptions
        {
            Format = GifFormat.Instance,
            EncoderOptions = new GifEncoderOptions { MaxColors = Math.Clamp(maxColors, 2, 256) }
        }, ct);

    public void SaveWebP(string path, int quality, CancellationToken ct = default)
        => Save(path, new SaveOptions
        {
            Format = WebPFormat.Instance,
            EncoderOptions = new WebPEncoderOptions { Quality = quality, Lossless = false }
        }, ct);

    private void Save(string path, SaveOptions options, CancellationToken ct)
    {
        if (_frames.Count == 0) throw new InvalidOperationException("No frames to encode.");
        var animation = Image.FromFrames(_frames, Math.Max(0, loopCount));
        using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
        animation.Save(output, options.Format!, options, ct);
        if (_frames.Count == 1) return;
        // FromFrames retains source delays, which are zero for generated stills. Walk only
        // the container headers, never search compressed image data for marker bytes.
        var written = options.Format == GifFormat.Instance ? WriteGifDelays(output) : WriteWebPDelays(output);
        if (written != _frames.Count) throw new InvalidDataException("Encoded frame count changed.");
    }

    private int WriteGifDelays(Stream stream)
    {
        static int PaletteBytes(int packed) => (packed & 128) == 0 ? 0 : 6 << (packed & 7);
        stream.Position = 10;
        var table = PaletteBytes(stream.ReadByte());
        stream.Position = 13 + table;
        var index = 0;
        Span<byte> delay = stackalloc byte[2];
        while (stream.Position < stream.Length)
        {
            switch (stream.ReadByte())
            {
                case 0x3b: return index;
                case 0x21:
                    if (stream.ReadByte() == 0xf9)
                    {
                        stream.Position += 2;
                        var ticks = Math.Clamp((int)Math.Round(_delays[index++] / 10d), 1, ushort.MaxValue);
                        BinaryPrimitives.WriteUInt16LittleEndian(delay, (ushort)ticks);
                        stream.Write(delay);
                        stream.Position += 2;
                        continue;
                    }
                    break;
                case 0x2c:
                    stream.Position += 8;
                    var local = PaletteBytes(stream.ReadByte());
                    stream.Position += local + 1;
                    break;
                default: throw new InvalidDataException("Unexpected GIF block.");
            }
            while (stream.ReadByte() is > 0 and var length) stream.Position += length;
        }
        return index;
    }

    private int WriteWebPDelays(Stream stream)
    {
        stream.Position = 12;
        Span<byte> header = stackalloc byte[8];
        var index = 0;
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(header);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            var next = stream.Position + size + (size & 1);
            if (header[..4].SequenceEqual("ANMF"u8))
            {
                stream.Position += 12;
                BinaryPrimitives.WriteInt32LittleEndian(header, Math.Clamp(_delays[index++], 1, 0xffffff));
                stream.Write(header[..3]);
            }
            stream.Position = next;
        }
        return index;
    }
}
