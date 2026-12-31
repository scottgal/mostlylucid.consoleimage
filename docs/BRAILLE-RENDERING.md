# Braille Rendering: 8x Resolution ASCII Art

**How ConsoleImage achieves ultra-high-resolution terminal graphics using Unicode braille characters**

## Introduction

Traditional ASCII art is limited by a fundamental constraint: each character cell can only display one symbol. Whether you use `@`, `#`, or `.`, you get exactly one "pixel" per character position. But what if we could pack **eight pixels** into every character cell?

That's exactly what braille rendering does. By using Unicode braille characters (U+2800–U+28FF), we can represent a 2×4 grid of dots within each character cell, effectively multiplying our resolution by 8x compared to traditional ASCII art.

```
Traditional ASCII (1 pixel/cell):     Braille (8 pixels/cell):

  @@@@@@                              ⣿⣿⣿⣿⣿⣿
  @    @                              ⡇    ⢸
  @    @          vs                  ⡇    ⢸
  @@@@@@                              ⣿⣿⣿⣿⣿⣿
```

## The Unicode Braille Block

### Character Structure

Unicode braille characters encode an 8-dot pattern in a 2×4 grid:

```
┌─────┬─────┐
│  1  │  4  │  ← Row 0
├─────┼─────┤
│  2  │  5  │  ← Row 1
├─────┼─────┤
│  3  │  6  │  ← Row 2
├─────┼─────┤
│  7  │  8  │  ← Row 3
└─────┴─────┘
  Col0  Col1
```

Each dot corresponds to a specific bit in the character code:

| Dot Position | Bit Value |
|--------------|-----------|
| Dot 1 (top-left) | 0x01 |
| Dot 2 | 0x02 |
| Dot 3 | 0x04 |
| Dot 4 (top-right) | 0x08 |
| Dot 5 | 0x10 |
| Dot 6 | 0x20 |
| Dot 7 (bottom-left) | 0x40 |
| Dot 8 (bottom-right) | 0x80 |

The character code is simply: `0x2800 + (bit pattern)`

```mermaid
graph TD
    subgraph "Braille Character Encoding"
        A["Image Region<br/>2×4 pixels"] --> B["Threshold Each Pixel"]
        B --> C["Build 8-bit Pattern"]
        C --> D["0x2800 + pattern"]
        D --> E["Unicode Character ⣿"]
    end

    style A stroke:#4a9eff
    style B stroke:#4a9eff
    style C stroke:#00aa00
    style D stroke:#00aa00
    style E stroke:#ff6600
```

### Why This Encoding?

The braille encoding follows the historical Braille system, where dots 1-6 form the original 6-dot Braille (used for letters), and dots 7-8 were added later for computer Braille. This explains the seemingly odd bit ordering - it preserves compatibility with traditional Braille text.

## The rendering pipeline

Each terminal cell needs two horizontal and four vertical samples. The renderer accounts for the character aspect ratio and resizes the image in linear light using Lanczos3. It composites transparency against the terminal background before measuring brightness.

### Single-color Braille

On a dark background, ANSI color and greyscale use a fixed 8×8 Bayer pattern. Each pixel keeps its own threshold as the video moves. In monochrome, serpentine Floyd–Steinberg distributes the full interior error across four neighbors, reversing direction each row.

Use `--no-dither` for continuous shape matching. [Dual-color Braille](DUAL-COLOR.md) fits two colors and a pattern together.

## Vector Glyph Shape Matching

With diffusion disabled, the still-image renderer uses **8-dimensional shape vector matching** to find the braille character whose dot pattern best represents each 2×4 pixel region. This is the same core idea behind the ASCII renderer's 6D shape matching (from Alex Harri's algorithm), adapted for braille's 8-dot grid.

### Why Not Just Threshold Each Dot?

A naive approach checks each of the 8 pixel positions against a threshold and builds the braille code bit by bit. This works, but it's sensitive to noise at dot boundaries - a single pixel hovering near the threshold can flicker on and off between frames, and spatial aliasing produces jagged edges.

Shape vector matching treats the entire 2×4 cell as a unit, finding the braille pattern whose overall shape is the closest geometric match. This produces smoother, more stable output because the decision considers all 8 positions together rather than independently.

### Concentric Ring Sampling

Each dot position is sampled using **concentric rings** rather than a single pixel lookup. This averages brightness over a small circular area around each dot center, making the result robust to sub-pixel positioning:

```
           ┌─ Outer ring (8 points, radius r)
           │   ┌─ Inner ring (4 points, radius r/2)
           │   │   ┌─ Center point
           │   │   │
           ·   ·   ●   ·   ·
         ·       ·   ·       ·
        ·    ·   ●   ·    ·
         ·       ·   ·       ·
           ·   ·   ●   ·   ·

  Total: 1 center + 4 inner + 8 outer = 13 samples per dot
```

For each of the 8 dot positions in the 2×4 cell:

1. **Center point**: Direct pixel lookup at dot center
2. **Inner ring**: 4 points at radius × 0.5, evenly spaced
3. **Outer ring**: 8 points at full radius, offset by π/8 from inner ring

The average of all samples gives a **coverage value** between 0.0 (white/empty) and 1.0 (black/filled) - a continuous value rather than a binary on/off.

```csharp
// Dot center positions within a 2×4 pixel cell:
//   Col 0: x = px + 0.5    Col 1: x = px + 1.5
//   Row 0: y = py + 0.5    Row 1: y = py + 1.5
//   Row 2: y = py + 2.5    Row 3: y = py + 3.5
//
// Sampling radius: 0.35 pixels (relative to half-pixel spacing)
```

### 8D Shape Vectors

Each braille pattern (0x00–0xFF) is represented as an **8-dimensional vector** where each component corresponds to one dot position:

```
Pattern ⣿ (0xFF, all dots ON):  [1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0, 1.0]
Pattern ⠀ (0x00, all dots OFF): [0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0]
Pattern ⡇ (0x47, left column):  [1.0, 0.0, 1.0, 0.0, 1.0, 0.0, 1.0, 0.0]
Pattern ⣤ (0xE4, bottom half):  [0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 1.0, 1.0]
Pattern ⠛ (0x1B, top half):     [1.0, 1.0, 1.0, 1.0, 0.0, 0.0, 0.0, 0.0]
```

The vector index maps to the 2×4 grid in row-major order:

```
Index:  [0] [1]     Braille:  1  4
        [2] [3]               2  5
        [4] [5]               3  6
        [6] [7]               7  8
```

These 256 vectors are generated **mathematically** from the Unicode braille standard - no font rendering is needed (unlike ASCII mode, which must render each glyph to measure its shape). Each component is simply 1.0 if the corresponding bit is set in the braille code, 0.0 otherwise:

```csharp
// Dot bit positions: index → Unicode braille bit
private static readonly int[] DotBits = [0x01, 0x08, 0x02, 0x10, 0x04, 0x20, 0x40, 0x80];

// Generate all 256 pattern vectors
for (int code = 0; code < 256; code++)
    for (int dot = 0; dot < 8; dot++)
        vectorData[code * 8 + dot] = (code & DotBits[dot]) != 0 ? 1.0f : 0.0f;
```

### SIMD Brute-Force Matching

To find the best braille character for a sampled cell, we compute the **squared Euclidean distance** between the 8D sample vector and all 256 pattern vectors, selecting the minimum. With only 256 candidates × 8 dimensions, brute force is faster than any tree structure - and it vectorizes perfectly.

On CPUs with AVX support, all 8 floats fit in a single `Vector256<float>`, making the inner loop a single SIMD subtraction, multiplication, and horizontal sum:

```csharp
// Load 8-float sample vector once
var targetVec = Vector256.Create(
    target[0], target[1], target[2], target[3],
    target[4], target[5], target[6], target[7]);

// Compare against all 256 braille patterns
for (int i = 0; i < 256; i++)
{
    var charVec = Vector256.Create(/* 8 floats for pattern i */);
    var diff = targetVec - charVec;
    var squared = diff * diff;
    var dist = Vector256.Sum(squared);  // Single instruction on AVX

    if (dist < bestDist) { bestDist = dist; bestIdx = i; }
}
```

### Quantized Caching

Many cells produce similar coverage vectors (e.g., solid regions of an image). To avoid redundant matching, vectors are **quantized to 4 bits per component** and used as cache keys:

```
8 components × 4 bits = 32 bits → fits in a single int
```

Each component value (0.0–1.0) maps to one of 16 levels (0–15). This gives a maximum of 2³² ≈ 4 billion possible keys, but in practice images produce far fewer unique patterns. The cache uses a `ConcurrentDictionary<int, char>` for thread-safe access during parallel rendering.

### Worked Example

Consider a cell from a diagonal edge where the top-left is dark and bottom-right is bright:

```
Pixel brightness:        Sampled coverage (13-point rings):
┌──────┬──────┐          ┌──────┬──────┐
│ 0.05 │ 0.25 │          │ 0.92 │ 0.71 │
├──────┼──────┤          ├──────┼──────┤
│ 0.10 │ 0.45 │   →      │ 0.88 │ 0.52 │
├──────┼──────┤          ├──────┼──────┤
│ 0.40 │ 0.80 │          │ 0.57 │ 0.18 │
├──────┼──────┤          ├──────┼──────┤
│ 0.75 │ 0.95 │          │ 0.23 │ 0.04 │
└──────┴──────┘          └──────┴──────┘

Sample vector: [0.92, 0.71, 0.88, 0.52, 0.57, 0.18, 0.23, 0.04]

Closest patterns (by squared distance):
  ⠛ (0x1B) = [1,1,1,1,0,0,0,0]  dist = 0.41   ← top half
  ⡇ (0x47) = [1,0,1,0,1,0,1,0]  dist = 0.93
  ⠫ (0x2B) = [1,1,0,1,1,0,0,0]  dist = 0.72
  ⠻ (0x3B) = [1,1,0,1,1,1,0,0]  dist = 0.36   ← best match ✓

Result: ⠻ (top-left 5 dots lit, bottom-right 3 dots off)
```

The shape matcher picks `⠻` because its dot pattern best approximates the continuous coverage gradient - better than simple thresholding which might produce `⠛` (hard top/bottom split) or `⣿`/`⠀` (all-or-nothing).

### Comparison: ASCII 6D vs Braille 8D

| Aspect | ASCII (`CharacterMap`) | Braille (`BrailleCharacterMap`) |
|--------|----------------------|-------------------------------|
| **Vector dimensions** | 6D (2×3 area grid) | 8D (2×4 dot grid) |
| **Character count** | 95 (printable ASCII) | 256 (all braille patterns) |
| **Vector generation** | Font rendering (needs `.ttf`) | Mathematical (Unicode-defined) |
| **Sampling method** | 37 points per circle, 6 circles | 13 points per dot, 8 dots |
| **Matching strategy** | KD-tree + SIMD brute force | SIMD brute force (256 is small) |
| **Cache key** | 5 bits × 6 = 30 bits | 4 bits × 8 = 32 bits |
| **Resolution** | 1 pixel per cell | 8 pixels per cell |

The ASCII renderer uses a **KD-tree** for fast lookup among 95 characters in 6D space. The braille renderer skips the tree entirely - with only 256 patterns and AVX processing all 8 dimensions in one instruction, linear scan is faster than tree traversal overhead.

Both approaches share the same insight from Alex Harri's algorithm: represent visual patterns as vectors in a metric space, then find the nearest neighbor. The difference is that ASCII must render each font glyph to discover its shape, while braille patterns are defined by the Unicode standard and can be generated purely from the bit encoding.

## Color and dot coverage

Dark colors can disappear when both the number of dots and their foreground intensity fall in proportion to brightness. For example, 25% coverage with a 25% foreground gives only 6.25% average intensity on black.

For color on dark terminals, the strongest RGB channel raised to 0.85 sets the ordered dither coverage. The lit samples determine the foreground hue. Each dot covers a fraction of its nominal area. Measurements of ⣿ in Menlo, Monaco, Courier and Apple Symbols with macOS font fallback ranged from 16% to 23% of the cell. The renderer estimates 20% for a full glyph and scales it by the fraction of dots set. This is a fixed model, not detection of your terminal font.

The renderer brightens the foreground up to 1.8× within channel headroom. It then uses the remaining space to match the gamma-adjusted mean color of the cell. With estimated ink fraction `a`, the approximate light balance per channel is `target² = a × foreground² + (1 − a) × background²`. Greyscale ANSI and monochrome retain their own paths. Brightness cutoffs are opt-in.

## Video Optimization

Delta rendering compares each cell with the last one actually displayed. With `--dejitter`, the default `--color-threshold` is 4 channel levels. Small changes accumulate until an update is needed. Set the threshold to 0 for exact color comparisons.

## Performance Optimizations

### Parallel Processing

For larger images, we process rows in parallel:

```csharp
if (pixelHeight > 64)  // Worth parallelizing
{
    Parallel.For(0, cellHeight, row =>
    {
        ProcessRow(row, buffer, width, threshold, output);
    });
}
else
{
    for (int row = 0; row < cellHeight; row++)
    {
        ProcessRow(row, buffer, width, threshold, output);
    }
}
```

### Stack Allocation

For small buffers (histograms, pixel blocks), we use stack allocation to avoid heap pressure:

```csharp
Span<int> histogram = stackalloc int[256];
Span<Rgba32> cellPixels = stackalloc Rgba32[8];
```

### Lookup Tables

Bit position mapping uses a precomputed lookup table:

```csharp
private static readonly int[] BitPositions = { 0, 1, 2, 6, 3, 4, 5, 7 };

private static int GetBitPosition(int dotIndex)
{
    return BitPositions[dotIndex];
}
```

## Results

The braille renderer produces remarkably detailed output:

| Mode | Resolution per Cell | Best For |
|------|---------------------|----------|
| ASCII | 1×1 | Compatibility, artistic style |
| ColorBlocks | 1×2 | Photos, high color fidelity |
| **Braille** | **2×4** | **Maximum detail, line art, text** |

### Example Comparison

For a 100×50 character output:

| Mode | Effective Pixels |
|------|------------------|
| ASCII | 100 × 50 = 5,000 |
| ColorBlocks | 100 × 100 = 10,000 |
| Braille | 200 × 200 = 40,000 |

Braille provides **8x the resolution** of ASCII and **4x the resolution** of color blocks.

## Dual-color mode

Dual mode chooses a dot pattern and two RGB means together for each 2×4 cell. It evaluates all 127 distinct nonempty partitions of the eight samples. This preserves small local edges and hue differences even when both colors fall on the same side of a global brightness threshold.

### Color Strategies

Four strategies control how FG and BG colors relate:

| Strategy | FG | BG | Use when |
|---|---|---|---|
| `value` | Bright pixel average | Dark pixel average | Photorealistic output |
| `complement` | Source average | Hue-shifted 180°, 30% lightness | High-contrast glow effect |
| `warmcool` | Warm pixels (higher R+G−B) | Cool pixels | Depth cues from color temperature |
| `saturate` | +30% saturation | −60% saturation | Stylized, poster-like appearance |

### Temporal Stability in Dual-Color

Dejitter checks both foreground and background. Use `--colors N` to request palette reduction separately.

For the full documentation including sample images and usage examples, see [DUAL-COLOR.md](DUAL-COLOR.md).

---

## Measuring tone fidelity

On macOS, install NumPy and make Swift and FFmpeg available. Run the following against a video with fine detail.

```bash
python3 scripts/check-braille.py path/to/consoleimage path/to/video.mp4
```

The check reads ANSI output at 80×22 cells and gamma 1. It rasterizes all 256 Braille masks with AppKit at 28 pixels and measures the ink in each dot region. Block mode uses ideal half cells. The tone error is the RMS error of cell-average luma. The detail score projects the rendered variation inside each cell onto the corresponding source variation. Unrelated noise gets no credit. A score of 100% indicates a matching contrast amplitude and does not imply a perfect image.

In a 14-frame zoo clip, mean source luma was 104.22 on a 0–255 scale. The following results average the four fonts. Actual terminals vary in font fallback, antialiasing and line spacing.

| Output | Mean luma | Cell tone RMSE | Detail |
|---|---:|---:|---:|
| Blocks | 105.06 | 4.51 | 44.15% |
| Color Braille before compensation | 36.81 | 72.30 | 8.40% |
| Color Braille with compensation | 103.09 | 1.91 | 10.55% |
| Dual before contrast adjustment | 92.65 | 16.46 | 19.57% |
| Dual with contrast adjustment | 98.01 | 10.41 | 44.83% |

## References

- [Unicode Braille Patterns Block](https://unicode.org/charts/PDF/U2800.pdf)
- [Otsu's Method (Wikipedia)](https://en.wikipedia.org/wiki/Otsu%27s_method)
- [Atkinson Dithering](https://beyondloom.com/blog/dither.html)
- [Original ASCII Rendering Algorithm by Alex Harri](https://alexharri.com/blog/ascii-rendering)
