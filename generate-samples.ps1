# Run with PowerShell 7 from the repository root.
param([string]$MediaDir = "samples", [string]$Video, [string]$StarTrek)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$samplesDir = "samples"
dotnet build ConsoleImage -c Release --verbosity quiet
$cli = "ConsoleImage/bin/Release/net11.0/consoleimage.dll"
$portrait = "samples/portrait.jpg"
$mountain = "samples/mountain.jpg"
$wiggum = "samples/wiggum_loop.gif"

function Generate-Sample {
    param(
        [string]$InputFile,
        [string]$OutputFile,
        [string]$ExtraArgs,
        [string]$Description
    )

    if (-not (Test-Path $InputFile)) {
        Write-Host "  Skipping $OutputFile (input not found)" -ForegroundColor Yellow
        return
    }

    Write-Host "  $Description" -ForegroundColor White
    $options = $ExtraArgs -split ' '
    $output = Join-Path $samplesDir $OutputFile
    & dotnet $cli $InputFile -o $output --colors 256 @options
    if ($LASTEXITCODE -ne 0 -or !(Test-Path $output)) { throw "Failed to render $output" }
    # Published examples must not include the creator's absolute source path.
    if ($OutputFile.EndsWith(".cidz")) {
        $bytes = [IO.File]::ReadAllBytes((Resolve-Path $output))
        $payload = [IO.MemoryStream]::new($bytes, 6, $bytes.Length - 6)
        $reader = [IO.StreamReader]::new([IO.Compression.BrotliStream]::new($payload, [IO.Compression.CompressionMode]::Decompress))
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $name = if ($OutputFile -eq "video_sample.cidz") { "sample.mp4" } else { "moviebill-logo.gif" }
        $text = $text -replace '"SourceFile":"(?:[^"\\]|\\.)*"', ('"SourceFile":"' + $name + '"')
        $buffer = [IO.MemoryStream]::new()
        $buffer.Write($bytes, 0, 6)
        $writer = [IO.Compression.BrotliStream]::new($buffer, [IO.Compression.CompressionMode]::Compress)
        try { $writer.Write([Text.Encoding]::UTF8.GetBytes($text)) } finally { $writer.Dispose() }
        [IO.File]::WriteAllBytes((Resolve-Path $output), $buffer.ToArray())
    }
}

# Portrait samples - ASCII mode (note: -a required since braille is now default)
Generate-Sample $portrait "demo_portrait_ascii.gif" "-a -w 80" "Portrait ASCII"
Generate-Sample $portrait "demo_portrait_blocks.gif" "-b -w 80" "Portrait Blocks"
Generate-Sample $portrait "demo_portrait_braille.gif" "-B -w 80" "Portrait Braille"
Generate-Sample $portrait "demo_portrait_edge.gif" "-a -w 80 --edge" "Portrait Edge Detection"
Generate-Sample $portrait "demo_portrait_simple.gif" "-a -w 80 -p simple" "Portrait Simple Preset"
Generate-Sample $portrait "demo_portrait_block.gif" "-a -w 80 -p block" "Portrait Block Preset"

# Mountain/landscape samples
Generate-Sample $mountain "demo_mountain_ascii.gif" "-a -w 100" "Mountain ASCII"
Generate-Sample $mountain "demo_mountain_blocks.gif" "-b -w 100" "Mountain Blocks"
Generate-Sample $mountain "demo_mountain_braille.gif" "-B -w 100" "Mountain Braille"

foreach ($mode in "ascii","blocks","braille","mono","matrix") {
    Generate-Sample $mountain "landscape_$mode.gif" "--$mode -w 100 --gif-length 2 --gif-font-size 6 --gif-fps 10" "Landscape $mode"
}
Generate-Sample $mountain "landscape_matrix_fullcolor.gif" "--matrix --matrix-fullcolor -w 100 --gif-length 2 --gif-font-size 6 --gif-fps 10" "Landscape Matrix color"
Generate-Sample $mountain "landscape_mono_160.gif" "--mono -w 160" "Landscape 160"
Generate-Sample $mountain "landscape_mono_wide.gif" "--mono -w 200" "Landscape wide"
foreach ($strategy in "value","warmcool","saturate","complement") {
    Generate-Sample $wiggum "wiggum_dual_$strategy.gif" "--dual --dual-strategy $strategy -w 80" "Dual $strategy"
}

# Animation samples (wiggum)
Generate-Sample $wiggum "wiggum_ascii.gif" "-a -w 80" "Animation ASCII"
Generate-Sample $wiggum "wiggum_blocks.gif" "-b -w 80" "Animation Blocks"
Generate-Sample $wiggum "wiggum_braille.gif" "-B -w 80" "Animation Braille"
Generate-Sample $wiggum "wiggum_mono.gif" "--mono -w 80" "Animation Monochrome"

# Gamma comparison samples (ASCII mode)
Generate-Sample $portrait "demo_gamma_1.0.gif" "-a -w 80 --gamma 1.0" "Portrait Gamma 1.0 (no correction)"
Generate-Sample $portrait "demo_gamma_0.85.gif" "-a -w 80 --gamma 0.85" "Portrait Gamma 0.85 (brighter)"
Generate-Sample $portrait "demo_gamma_0.7.gif" "-a -w 80 --gamma 0.7" "Portrait Gamma 0.7 (much brighter)"

# Matrix mode samples
Generate-Sample $portrait "matrix_portrait_final.gif" "-w 60 --matrix --gif-length 2 --gif-font-size 6 --gif-fps 10" "Matrix Classic Green"
Generate-Sample $mountain "matrix_mountain_fullcolor.gif" "-w 80 --matrix --matrix-fullcolor --gif-length 2 --gif-font-size 6 --gif-fps 10" "Matrix Full Color"
Generate-Sample $portrait "matrix_binary.gif" "-w 60 --matrix --matrix-alphabet 01 --gif-length 2 --gif-font-size 6 --gif-fps 10" "Matrix Binary Rain"

# Moviebill samples (logo animation)
$moviebill = "samples/moviebill-logo.gif"
Generate-Sample $moviebill "moviebill_ascii.gif" "-a -w 60" "Moviebill ASCII"
Generate-Sample $moviebill "moviebill_blocks.gif" "-b -w 60" "Moviebill Blocks"
Generate-Sample $moviebill "moviebill_braille.gif" "-B -w 60" "Moviebill Braille"
Generate-Sample $moviebill "moviebill_mono.gif" "--mono -w 60" "Moviebill Monochrome"
Generate-Sample $moviebill "moviebill_matrix.gif" "--matrix -w 60" "Moviebill Matrix"
Generate-Sample $moviebill "moviebill_matrix_red.gif" "--matrix --matrix-color red -w 60" "Moviebill Matrix Red"

# Boingball samples (classic Amiga demo)
$boingball = Join-Path $MediaDir "boingball_10_80x80_256.gif"
Generate-Sample $boingball "boingball_ascii.gif" "-a -w 60" "Boingball ASCII"
Generate-Sample $boingball "boingball_blocks.gif" "-b -w 60" "Boingball Blocks"
Generate-Sample $boingball "boingball_braille.gif" "-B -w 60" "Boingball Braille"
Generate-Sample $boingball "boingball_mono.gif" "--mono -w 60" "Boingball Monochrome"

# Earth samples (color fidelity test - rich colors on dark background)
$earth = Join-Path $MediaDir "Earth.gif"
Generate-Sample $earth "earth_braille.gif" "-B -w 60" "Earth Braille"
Generate-Sample $earth "earth_blocks.gif" "-b -w 60" "Earth Blocks"

# Hack the Planet samples (Hackers movie - great for Matrix mode)
$hackers = Join-Path $MediaDir "hacktheplanet.gif"
Generate-Sample $hackers "hacktheplanet_ascii.gif" "-a -w 80" "Hack the Planet ASCII"
Generate-Sample $hackers "hacktheplanet_braille.gif" "-B -w 60" "Hack the Planet Braille"
Generate-Sample $hackers "hacktheplanet_matrix.gif" "--matrix -w 60" "Hack the Planet Matrix"

# Fifth Element samples (vibrant sci-fi)
$fifthelement = Join-Path $MediaDir "fifthelement_beckon.gif"
Generate-Sample $fifthelement "fifthelement_braille.gif" "-B -w 60" "Fifth Element Braille"

# Jurassic Park samples (iconic scene)
$jurassicpark = Join-Path $MediaDir "JurassicPark.gif"
Generate-Sample $jurassicpark "jurassicpark_braille.gif" "-B -w 60" "Jurassic Park Braille"

# Status line samples - showing progress/info below the frame
Generate-Sample $wiggum "status_ascii.gif" "-a -w 80 --status" "Animation with Status Line (ASCII)"
Generate-Sample $wiggum "status_braille.gif" "-B -w 80 --status" "Braille with Status Line (burned in)"

# Video samples with status line (short clips)
if (!$Video) {
    $Video = Join-Path ([IO.Path]::GetTempPath()) "consoleimage-$([guid]::NewGuid()).mp4"
    $generated = $true
    ffmpeg -loglevel error -f lavfi -i "testsrc2=size=320x180:rate=12:duration=3" -c:v mpeg4 $Video
}
try {
    foreach ($mode in "ascii","braille","mono") {
        Generate-Sample $Video "video_${mode}_status.gif" "--$mode -w 80 --status --duration 3" "Video $mode"
    }
    Generate-Sample $Video "video_blocks.gif" "--blocks -w 80 --duration 3" "Video blocks"
    Generate-Sample $Video "video_sample.cidz" "-a -w 60 --duration 5" "Video document"
    Copy-Item samples/video_ascii_status.gif samples/video_status_ascii.gif -Force
    Copy-Item samples/video_braille_status.gif samples/video_status_braille.gif -Force
} finally {
    if ($generated) { Remove-Item -LiteralPath $Video }
}
if ($StarTrek) {
    Generate-Sample $StarTrek "startrek_braille.gif" "-B -w 60 -ss 120 --duration 3" "Star Trek"
}
Generate-Sample $moviebill "moviebill-logo.cidz" "-B -w 60" "Moviebill document"
& "$PSScriptRoot/generate-matrix-demos.ps1"
