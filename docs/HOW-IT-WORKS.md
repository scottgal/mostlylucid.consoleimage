# How It Works

Technical deep-dive into the rendering algorithm and performance optimizations.

**See also:** [README](../README.md) | [Braille Rendering](BRAILLE-RENDERING.md) | [Library API](LIBRARY-API.md)

---

## The Shape-Matching Algorithm

The ASCII renderer uses a six-component shape descriptor inspired by [Alex Harri’s ASCII rendering article](https://alexharri.com/blog/ascii-rendering).

### 1. Measure the glyphs

Draw each character in a tall cell with a shared baseline. Average the ink across six rectangular regions. Sampling the whole area catches thin strokes such as the underscore.

```
top left     top right
middle left  middle right
bottom left  bottom right
```

Normalize average ink to the densest glyph in the chosen set. Retain local differences around each glyph’s mean. Cache these vectors by resolved font, glyph set, raster size and format version.

### 2. Measure the source

Resample each output cell to 6×12 pixels and average six 3×4 regions. On dark terminals, bright pixels require more ink. On light terminals, dark pixels require more ink. Transparent pixels contribute no ink.

### 3. Enhance contrast

For each region, a brighter neighbor supplies a normalization scale. This reduces weaker values at a boundary without copying the neighbor into the cell. Within a cell, the maximum component is preserved while lower values are reduced by the contrast power.

### 4. Match the character

Minimize squared distance to the cached glyph vectors. Quantized lookup keys use five bits per component. Directional edge characters use an absolute Sobel threshold and must belong to the requested alphabet. Smooth gradients stay on the shape-matching path.

### 5. Set the foreground

Average source colors weighted by visible ink. On dark terminals compensate for sparse glyphs by scaling color according to the inverse square root of relative glyph density. Limit the gain to preserve hue. `--no-color` leaves the character choices visible without ANSI foregrounds.

### 6. Animation Optimization

For GIFs, frame differencing computes only changed pixels between frames, using ANSI cursor positioning to update efficiently.

---

## Checking ASCII shape and fill

On macOS, use Swift, NumPy and FFmpeg to compare emitted text with the source. The script uses the bundled landscape and portrait by default and accepts other stills after the executable path.

```bash
python3 scripts/check-ascii.py path/to/consoleimage
```

For each font, normalize ink to the densest printable glyph. Compare average ink per cell with average source luma for fill correlation. Subtract the mean within each cell and compare the remaining six regional values for detail correlation. A perfectly uniform input has no measurable detail correlation.

| Image | Fill correlation before | Fill correlation after | Detail correlation before | Detail correlation after |
|---|---:|---:|---:|---:|
| Mountain | −0.17 | 0.95 | 0.01 | 0.36 |
| Portrait | −0.27 | 0.98 | 0.00 | 0.23 |

These are 80-column, plain ASCII measurements with AppKit fonts on macOS. They compare two ConsoleImage builds. A high fill correlation can coexist with lost fine detail.

## Performance

### Computation

- **SIMD optimized**: Uses `Vector128`/`Vector256` for distance calculations
- **Parallel processing**: Multi-threaded rendering for ASCII, ColorBlock, and Braille modes
- **Caching**: Quantized vector lookups cached with 5-bit precision
- **Optimized bounds checking**: Branchless `(uint)x < (uint)width` pattern

### Animation Smoothness

Multiple techniques ensure flicker-free animation:

- **DECSET 2026 Synchronized Output**: Batches frame output for atomic rendering (supported by Windows Terminal, WezTerm, Ghostty, Alacritty, iTerm2)
- **Diff-based rendering**: Only updates changed lines between frames - no per-line clearing that causes black flashes
- **Overwrite with padding**: Lines are overwritten in place with space padding, eliminating flicker completely
- **Dynamic resize**: Animations automatically re-render when you resize the console window
- **Smooth loop transitions**: Automatic interpolation between last and first frames creates seamless loops
- **Cursor hiding**: `\x1b[?25l` hides cursor during playback
- **Pre-buffering**: All frames, diffs, and transitions converted to strings before playback
- **Immediate flush**: `Console.Out.Flush()` after each frame
