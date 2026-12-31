# Dual-Color Braille Mode

**The best of both worlds: braille's 8x resolution combined with block mode's filled backgrounds.**

## Table of Contents

- [What Is Dual-Color Mode?](#what-is-dual-color-mode)
- [Quick Start](#quick-start)
- [How It Works](#how-it-works)
- [Color Strategies](#color-strategies)
- [Strategy Comparison](#strategy-comparison)
- [Technical Details](#technical-details)
- [Tips and Tricks](#tips-and-tricks)
- [Combining with Other Options](#combining-with-other-options)

---

## What Is Dual-Color Mode?

Color Braille uses an ordered dot pattern with a background that compensates for the gaps between dots. Dual mode instead picks the pattern and two colors together from the eight source samples. This can preserve edges between two similarly bright colors.

---

## Quick Start

```bash
# Enable dual-color with default strategy
consoleimage photo.jpg --dual

# Short form
consoleimage photo.jpg -D

# With a specific color strategy
consoleimage photo.jpg --dual --dual-strategy complement
consoleimage photo.jpg -D --ds warmcool

# Video with dual-color
consoleimage movie.mp4 --dual

# Slideshow with dual-color
consoleimage ./photos --dual --ds saturate
```

---

## How It Works

### Choosing the mask and colors together

A 2×4 cell has 256 possible masks. Swapping the foreground and background and flipping every bit gives the same eight samples. After removing duplicate and empty partitions, 127 choices remain.

For each choice, the renderer takes the RGB mean of each group. It selects the split that minimizes squared RGB error across all eight samples. For example, alternating red and green columns can have nearly equal brightness. A brightness threshold can lose this boundary completely. The RGB fit preserves both colors and the column positions.

The default strategy places the brighter group on the dots. Flat cells use a single color. The CLI uses gamma 1 in dual mode, and an explicit `--gamma` overrides it. Strategy and palette adjustments happen after fitting. Both regular and delta playback emit the selected background, including black.

### What information is lost?

A cell containing three or more distinct colors must approximate them with two. The fit models eight equal samples, while real terminal fonts draw dots smaller than the surrounding gaps. Font, terminal palette, gamma and temporal stabilization all affect the visible result. `--no-dither` changes single-color Braille only. Dual mode already operates on continuous RGB samples.

## Color Strategies

Control how FG and BG colors relate to each other with `--dual-strategy` (or `--ds`):

### `value` (default)

On a dark terminal the brighter group forms the dots. When the two group means differ by more than six luma levels, the renderer increases foreground intensity to compensate for sparse ink. If the brightest channel reaches its limit, the background can dim by up to 8% or six luma levels, whichever is smaller. Flat cells and nearly equal-luma boundaries keep their fitted colors. See [measured contrast and tone](BRAILLE-RENDERING.md#measuring-tone-fidelity).

```bash
consoleimage photo.jpg -D --ds value
```

**Best for:** Photorealistic images, portraits, landscapes. Produces the most accurate representation of the source.

### `complement`

FG = source pixel average (unchanged). BG = the complementary hue (180° shift on the color wheel), darkened to 30% lightness.

```bash
consoleimage photo.jpg -D --ds complement
```

**Best for:** Colorful animations, logos, artwork. Creates a vivid glow/halo effect where the background contrasts dramatically with the foreground dots. The darkened complement ensures the background never overwhelms the dots.

### `warmcool`

Warm pixels (red/yellow-dominated) become FG; cool pixels (blue-dominated) become BG. If the collected warm group would end up as BG, the two groups are swapped so warm is always foreground.

```bash
consoleimage photo.jpg -D --ds warmcool
```

Warmth is calculated as: `(R + 0.5×G − B) × 0.5`

**Best for:** Scenes with natural depth cues — firelight, sunsets, indoor scenes. Exploits the perceptual phenomenon where warm colors appear to advance and cool colors recede, adding a sense of depth.

### `saturate`

FG saturation is boosted 30%; BG saturation is reduced to 40% (60% desaturation). Hue and lightness are preserved for both.

```bash
consoleimage photo.jpg -D --ds saturate
```

**Best for:** Bold graphics, cartoons, high-contrast images. The hyper-saturated dots pop against the muted background, creating a stylized poster effect.

---

## Strategy Comparison

All four strategies applied to the same animated source:

| Value (default) | Complement | WarmCool | Saturate |
|---|---|---|---|
| <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_dual_value.gif" width="180" alt="Dual Value"> | <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_dual_complement.gif" width="180" alt="Dual Complement"> | <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_dual_warmcool.gif" width="180" alt="Dual WarmCool"> | <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_dual_saturate.gif" width="180" alt="Dual Saturate"> |
| Photorealistic | High contrast glow | Depth perception | Stylized pop |

Compare dual-color against standard braille on the same source:

| Standard Braille | Dual-Color (value) |
|---|---|
| <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_braille.gif" width="250" alt="Standard Braille"> | <img src="https://github.com/scottgal/mostlylucid.consoleimage/raw/master/samples/wiggum_dual_value.gif" width="250" alt="Dual-Color Braille"> |
| Single FG color, terminal BG shows through | Independent FG+BG from image data |

---

## Technical Details

### ANSI Sequence

Each cell in dual-color mode emits a 24-bit FG + 24-bit BG sequence:

```
ESC[38;2;<R>;<G>;<B>;48;2;<R>;<G>;<B>m<braille char>
```

This is 6 bytes of color data per cell vs 3 bytes in standard mode — the output is roughly 2× larger.

### Color Stability (Flicker Reduction)

With `--dejitter`, a cell with the same pattern can retain its displayed foreground and background while channel differences stay within `--color-threshold` (default 4). The comparison uses the last displayed cell so gradual changes are preserved. Palette reduction is controlled separately by `--colors N`.

### Terminal Background Detection

Dual-color mode always emits an explicit ANSI background color for every cell — it never outputs a bare space character that would expose the terminal's own background. This means dual-color output looks correct on any terminal color scheme, whether dark, light, or custom.

### Performance

The renderer skips the search for flat cells. For mixed cells it reuses subset sums across the 127 candidates and processes independent rows in parallel when enabled. The extra background escape codes increase output size. Repeated adjacent color pairs share an escape sequence.

---

## Tips and Tricks

**For video:** `--stabilize` is highly recommended in dual-color mode, as two independent color averages per cell are more susceptible to frame-to-frame drift than a single average.

```bash
consoleimage movie.mp4 --dual --stabilize
```

**For photos with transparency:** Dual-color mode respects the terminal background detection. If your terminal uses a light background, transparent pixels in PNG/WebP images will blend correctly against it rather than showing as black.

**For GIF output:** Dual-color GIFs are saved with a 256-color palette. The two-color-per-cell nature means more unique colors per frame; use `--gif-colors 256` (the default max) for best quality.

**Choosing a strategy:**

| Image type | Recommended strategy |
|---|---|
| Photo / portrait | `value` |
| Cartoon / animation | `complement` or `saturate` |
| Landscape / nature | `warmcool` |
| Logo / graphic | `saturate` |
| Sci-fi / neon | `complement` |

---

## Combining with Other Options

Dual-color works with all standard options:

```bash
# Dual-color with custom dimensions
consoleimage photo.jpg --dual -w 120 -h 40

# Dual-color video with temporal stability and subtitles
consoleimage movie.mp4 --dual --stabilize --subs auto

# Dual-color slideshow with 5-second hold
consoleimage ./photos --dual --ds saturate --delay 5

# Save dual-color video as compressed document
consoleimage movie.mp4 --dual -o movie_dual.cidz

# Dual-color with reduced palette for retro look
consoleimage photo.jpg --dual --colors 16

# Combine with gamma/contrast tuning
consoleimage photo.jpg --dual --gamma 1.2 --contrast 1.1
```

**See also:** [CLI Guide](CLI-GUIDE.md) | [Braille Rendering](BRAILLE-RENDERING.md) | [Library API](LIBRARY-API.md)
