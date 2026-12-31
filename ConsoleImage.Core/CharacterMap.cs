// ASCII Art Renderer - C# implementation based on Alex Harri's approach
// Original article: https://alexharri.com/blog/ascii-rendering
// Character shape vector generation using font rendering

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OneImage;
using OneImage.Text;
using System.Numerics;

namespace ConsoleImage.Core;

/// <summary>
///     Generates shape vectors for ASCII characters by rendering them and sampling regions.
///     Uses the same two-column, three-row coverage grid as the image sampler.
///     Thread-safe for concurrent rendering operations.
/// </summary>
public class CharacterMap
{
    private const string CacheVersion = "5";

    /// <summary>
    ///     Default ASCII character set: all printable ASCII (32-126).
    ///     Shape vectors are font-rendered and disk-cached, so the full set
    ///     gives the matching algorithm the best possible character for each cell.
    /// </summary>
    public static readonly string DefaultCharacterSet = BuildFullPrintableAscii();

    /// <summary>
    ///     Classic character set from Alex Harri's article (70 chars, lightest to darkest).
    ///     Use this if you want the traditional curated look.
    /// </summary>
    public static readonly string ClassicCharacterSet =
        " .'`^\",:;Il!i><~+_-?][}{1)(|\\/tfjrxnuvczXYUJCLQ0OZmwqpdbkhao*#MW&8%B@$";

    /// <summary>
    ///     Simple character set for basic rendering
    /// </summary>
    public static readonly string SimpleCharacterSet =
        " .:-=+*#%@";

    /// <summary>
    ///     Block character set for high-density output
    /// </summary>
    public static readonly string BlockCharacterSet =
        " ░▒▓█";

    /// <summary>
    ///     Extended character set with more gradations
    /// </summary>
    public static readonly string ExtendedCharacterSet =
        " `.-':_,^=;><+!rc*/z?sLTv)J7(|Fi{C}fI31tlu[neoZ5Yxjya]2ESwqkP6h9d4VpOGbUAKXHm8RD#$Bg0MNWQ%&@";

    /// <summary>
    ///     Build the full printable ASCII character set (32-126, 95 characters).
    ///     Every monospace-renderable character is included so the shape matching
    ///     algorithm has maximum freedom to find the best visual match.
    /// </summary>
    private static string BuildFullPrintableAscii()
    {
        var sb = new System.Text.StringBuilder(95);
        for (var c = 32; c <= 126; c++)
            sb.Append((char)c);
        return sb.ToString();
    }

    private readonly ConcurrentDictionary<int, char> _cache = new();
    private readonly int _cacheBits;

    // SIMD-optimized storage for brute force fallback
    private readonly char[] _characters = Array.Empty<char>();
    private readonly KdTree _kdTree;

    private readonly float[]
        _vectorData = Array.Empty<float>(); // Interleaved: [v0_0, v0_1, ..., v0_5, 0, 0, v1_0, ...]

    private readonly Dictionary<char, ShapeVector> _vectors = new();

    // Cache statistics for performance monitoring
    private long _cacheHits;
    private long _cacheMisses;

    public CharacterMap(string? characterSet = null, string? fontFamily = null,
        int cellSize = 32, int cacheBits = 5)
    {
        _cacheBits = cacheBits;
        characterSet ??= DefaultCharacterSet;

        // Generate shape vectors for each character
        GenerateVectors(characterSet, fontFamily, cellSize);

        // Build k-d tree for fast lookup
        var entries = _vectors.Select(kvp =>
            new KdTree.CharacterEntry(kvp.Key, kvp.Value));
        _kdTree = new KdTree(entries);

        // Build SIMD-friendly arrays for brute force (8 floats per char for AVX alignment)
        var charList = _vectors.Keys.ToArray();
        _characters = charList;
        _vectorData = new float[charList.Length * 8];
        for (var i = 0; i < charList.Length; i++)
        {
            var v = _vectors[charList[i]];
            var offset = i * 8;
            _vectorData[offset] = v.TopLeft;
            _vectorData[offset + 1] = v.TopRight;
            _vectorData[offset + 2] = v.MiddleLeft;
            _vectorData[offset + 3] = v.MiddleRight;
            _vectorData[offset + 4] = v.BottomLeft;
            _vectorData[offset + 5] = v.BottomRight;
            // _vectorData[offset + 6] = 0; // padding
            // _vectorData[offset + 7] = 0; // padding
        }
    }

    /// <summary>
    ///     Gets all available characters
    /// </summary>
    public IEnumerable<char> Characters => _vectors.Keys;

    /// <summary>
    ///     Number of characters in the map.
    /// </summary>
    public int Count => _characters.Length;

    /// <summary>
    ///     Gets the shape vector for a character
    /// </summary>
    public ShapeVector GetVector(char c)
    {
        return _vectors.TryGetValue(c, out var v) ? v : default;
    }

    private void GenerateVectors(string characterSet, string? fontFamily, int cellSize)
    {
        // Try loading from disk cache first
        var family = !string.IsNullOrEmpty(fontFamily) && SystemFonts.TryGet(fontFamily, out var requested)
            ? requested : GetDefaultMonospaceFont();
        var cacheKey = ComputeCacheKey(characterSet, family.Name, cellSize);
        if (TryLoadFromDiskCache(cacheKey, characterSet))
            return;

        // Cache miss - generate by rendering font
        var font = family.CreateFont(cellSize * 0.875f, FontStyle.Regular);

        foreach (var c in characterSet.Distinct())
        {
            var vector = RenderCharacterVector(c, font, cellSize);
            _vectors[c] = vector;
        }

        // Normalize vectors
        NormalizeVectors();

        // Save to disk cache for next time
        SaveToDiskCache(cacheKey);
    }

    private static string CacheDirectory
    {
        get
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(appData))
                return Path.Combine(appData, "consoleimage", "shapevectors");

            var home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home))
                return Path.Combine(home, ".local", "share", "consoleimage", "shapevectors");

            return Path.Combine(Path.GetTempPath(), "consoleimage", "shapevectors");
        }
    }

    private static string ComputeCacheKey(string characterSet, string? fontFamily, int cellSize)
    {
        var input = $"{characterSet}|{fontFamily ?? "system"}|{cellSize}|v{CacheVersion}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
    }

    private bool TryLoadFromDiskCache(string cacheKey, string characterSet)
    {
        try
        {
            var cachePath = Path.Combine(CacheDirectory, $"{cacheKey}.json");
            if (!File.Exists(cachePath))
                return false;

            var json = File.ReadAllText(cachePath);
            var cached = JsonSerializer.Deserialize(json, ShapeVectorCacheContext.Default.CachedShapeVectors);
            if (cached?.Vectors == null || cached.Version != CacheVersion)
                return false;

            // Restore vectors for characters in the set
            foreach (var c in characterSet.Distinct())
            {
                var key = c.ToString();
                if (cached.Vectors.TryGetValue(key, out var floats) && floats.Length == 6)
                    _vectors[c] = new ShapeVector(floats[0], floats[1], floats[2],
                        floats[3], floats[4], floats[5]);
            }

            return _vectors.Count == characterSet.Distinct().Count();
        }
        catch
        {
            return false;
        }
    }

    private void SaveToDiskCache(string cacheKey)
    {
        try
        {
            var dir = CacheDirectory;
            Directory.CreateDirectory(dir);
            var cachePath = Path.Combine(dir, $"{cacheKey}.json");

            var cached = new CachedShapeVectors
            {
                Version = CacheVersion,
                Vectors = new Dictionary<string, float[]>()
            };

            foreach (var (c, v) in _vectors)
                cached.Vectors[c.ToString()] = [v[0], v[1], v[2], v[3], v[4], v[5]];

            var json = JsonSerializer.Serialize(cached, ShapeVectorCacheContext.Default.CachedShapeVectors);
            File.WriteAllText(cachePath, json);
        }
        catch
        {
            // Non-critical - caching is best-effort
        }
    }

    private static FontFamily GetDefaultMonospaceFont()
    {
        string[] monospaceFonts =
        [
            "Menlo", "Consolas", "DejaVu Sans Mono", "Liberation Mono",
            "Courier New", "Lucida Console", "monospace"
        ];

        foreach (var fontName in monospaceFonts)
            if (SystemFonts.TryGet(fontName, out var family))
                return family;

        var families = SystemFonts.FamilyNames.Select(SystemFonts.Get).ToList();
        if (families.Count == 0)
            throw new InvalidOperationException("No fonts available on system");

        return families[0];
    }

    private static ShapeVector RenderCharacterVector(char c, Font font, int cellSize)
    {
        // Draw at a common origin. Centering each glyph by its ink bounds
        // moves underscores, commas and apostrophes into the middle of the cell.
        var width = Math.Max(2, (int)MathF.Round(cellSize * 0.53f));
        using var image = new PixelImage(width, cellSize, new Rgba32(255, 255, 255, 255));
        image.Draw(ctx => ctx.DrawText(c.ToString(), new TextOptions(font)
        {
            Origin = Vector2.Zero,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        }, new Rgba32(0, 0, 0, 255)));

        // Include every pixel, especially thin strokes between sample centers.
        Span<float> ink = stackalloc float[6];
        for (var row = 0; row < 3; row++)
        for (var col = 0; col < 2; col++)
        {
            var left = col * width / 2;
            var right = (col + 1) * width / 2;
            var top = row * cellSize / 3;
            var bottom = (row + 1) * cellSize / 3;
            var sum = 0;
            for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                sum += 255 - image[x, y].R;
            ink[row * 2 + col] = sum / (255f * (right - left) * (bottom - top));
        }
        return new ShapeVector(ink);
    }

    private void NormalizeVectors()
    {
        if (_vectors.Count == 0) return;

        // Anchor overall fill to the densest available glyph. Preserve local
        // variation around that mean instead of stretching each region separately.
        static float Mean(ShapeVector v) => (v[0] + v[1] + v[2] + v[3] + v[4] + v[5]) / 6;
        var maximum = _vectors.Values.Max(Mean);
        if (maximum == 0) return;

        Span<float> normalized = stackalloc float[6];
        foreach (var (glyph, vector) in _vectors)
        {
            var mean = Mean(vector);
            for (var i = 0; i < 6; i++)
                normalized[i] = Math.Clamp(mean / maximum + (vector[i] - mean) * 1.25f, 0, 1);
            _vectors[glyph] = new ShapeVector(normalized);
        }
    }

    /// <summary>
    ///     Find the best matching character for a shape vector.
    ///     Thread-safe with internal caching for repeated lookups.
    /// </summary>
    public char FindBestMatch(in ShapeVector target)
    {
        var cacheKey = target.GetQuantizedKey(_cacheBits);

        // Try to get from cache first (fast path)
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            Interlocked.Increment(ref _cacheHits);
            return cached;
        }

        Interlocked.Increment(ref _cacheMisses);

        // Use SIMD brute force for cache miss - ~10x faster than K-D tree for small character sets
        var result = FindBestMatchBruteForce(target);

        // Cache the result (GetOrAdd ensures thread safety)
        return _cache.GetOrAdd(cacheKey, result);
    }

    /// <summary>
    ///     Clear the lookup cache
    /// </summary>
    public void ClearCache()
    {
        _cache.Clear();
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _cacheMisses, 0);
    }

    /// <summary>
    ///     Get cache statistics for performance analysis.
    /// </summary>
    public (long Hits, long Misses, int CacheSize, double HitRate) GetCacheStats()
    {
        var hits = Interlocked.Read(ref _cacheHits);
        var misses = Interlocked.Read(ref _cacheMisses);
        var total = hits + misses;
        var hitRate = total > 0 ? (double)hits / total : 0.0;
        return (hits, misses, _cache.Count, hitRate);
    }

    /// <summary>
    ///     Find best match using SIMD brute force (for benchmarking).
    ///     Compares against all characters using vectorized distance calculation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public char FindBestMatchBruteForce(in ShapeVector target)
    {
        var count = _characters.Length;
        if (count == 0) return ' ';

        var bestDist = float.MaxValue;
        var bestIdx = 0;

        if (Vector256.IsHardwareAccelerated)
        {
            // Load target vector once (AVX)
            var targetVec = Vector256.Create(
                target.TopLeft, target.TopRight, target.MiddleLeft, target.MiddleRight,
                target.BottomLeft, target.BottomRight, 0f, 0f);

            for (var i = 0; i < count; i++)
            {
                var offset = i * 8;
                var charVec = Vector256.Create(
                    _vectorData[offset], _vectorData[offset + 1], _vectorData[offset + 2], _vectorData[offset + 3],
                    _vectorData[offset + 4], _vectorData[offset + 5], 0f, 0f);

                var diff = targetVec - charVec;
                var squared = diff * diff;
                var dist = Vector256.Sum(squared);

                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
        }
        else
        {
            // Scalar fallback
            for (var i = 0; i < count; i++)
            {
                var dist = target.DistanceSquaredTo(_vectors[_characters[i]]);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
        }

        return _characters[bestIdx];
    }
}

/// <summary>
///     Disk cache format for shape vectors. AOT-compatible via source generation.
/// </summary>
public class CachedShapeVectors
{
    public string Version { get; set; } = "2";
    public Dictionary<string, float[]> Vectors { get; set; } = new();
}

[JsonSerializable(typeof(CachedShapeVectors))]
[JsonSourceGenerationOptions(WriteIndented = false)]
public partial class ShapeVectorCacheContext : JsonSerializerContext
{
}