// ConsoleImage - Unified ASCII art CLI for images, GIFs, videos, and documents
// Supports multiple render modes: ASCII, ColorBlocks, Braille, Matrix

using System.CommandLine;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using ConsoleImage.Cli;
using ConsoleImage.Cli.Handlers;
using ConsoleImage.Cli.Utilities;
using ConsoleImage.Core;
using ConsoleImage.Core.Subtitles;
using ConsoleImage.Player;
using ConsoleImage.Transcription;
using ConsoleImage.Video.Core;
using Spectre.Console;

// Enable ANSI escape sequence processing on Windows
ConsoleHelper.EnableAnsiSupport();

// Easter egg: --ee plays hidden animation
if (args.Length == 1 && args[0] == "--ee")
{
    await PlayEasterEggAsync();
    return 0;
}

// Read managed metadata even for a single-file NativeAOT executable. Keep the
// commit suffix available from System.CommandLine's built-in --version option.
static string DisplayVersion()
{
    var assembly = Assembly.GetExecutingAssembly();
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    return version?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3) ?? "unknown";
}

// Keep the interactive prompt and short help independent of the full option list.
if (args.Length == 0)
{
    Console.WriteLine($"ConsoleImage {DisplayVersion()}    consoleimage <file or URL> [options]");
    Console.WriteLine("  -a ASCII   -b Blocks   -B Braille (default)   -M Matrix");
    Console.WriteLine("  consoleimage --help for common options, consoleimage man for all options");
    if (Console.IsInputRedirected) return 0;
    Console.Write("File or URL (Enter to quit): ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input)) return 0;
    args = ["--", input];
}

if (args is ["--help" or "-?" or "/?" or "-h"])
{
    Console.WriteLine($"""
        ConsoleImage {DisplayVersion()}    consoleimage <file or URL> [options]

          -B, --braille    Color Braille (default)    --dual    Two-color Braille
          -a, --ascii      ASCII art                  --mono    Plain Braille
          -b, --blocks     Color blocks               -M        Matrix rain
          -w, --width N    Width in columns           -h N      Height in rows
          --subs SOURCE    auto, whisper or a subtitle file
          -o, --output FILE    Save a GIF or .cidz document

        Try  consoleimage movie.mp4 --dual -w 100
        Run  consoleimage man  for all options, or  consoleimage tools  to check setup.
        """);
    return 0;
}

// Load saved calibration if exists
var savedCalibration = CalibrationHelper.Load();

// Create CLI options and root command
var cliOptions = new CliOptions();
var rootCommand = new RootCommand($"ConsoleImage {DisplayVersion()} renders images, GIFs, videos and documents.");
// -h takes a height. A standalone -h is handled above for convenience.
rootCommand.Options.OfType<System.CommandLine.Help.HelpOption>().Single().Aliases.Remove("-h");
cliOptions.AddToCommand(rootCommand);

// Add transcribe subcommand: consoleimage transcribe <input> -o output.vtt
var transcribeCommand = CreateTranscribeSubcommand();
rootCommand.Subcommands.Add(transcribeCommand);

// Add tools subcommand: consoleimage tools [--verify] [--clear-cache] [--redownload]
var toolsCommand = CreateToolsSubcommand();
rootCommand.Subcommands.Add(toolsCommand);

// Add config subcommand: consoleimage config [--init] [--path] [--show]
var configCommand = CreateConfigSubcommand();
rootCommand.Subcommands.Add(configCommand);

// Add plex subcommand: consoleimage plex [query] / plex login / plex play <id>
var plexCommand = CreatePlexSubcommand();
rootCommand.Subcommands.Add(plexCommand);

var manual = new Command("man", "Show all rendering, playback and export options");
var roff = new Option<bool>("--roff") { Description = "Generate a Unix manual page" };
manual.Options.Add(roff);
manual.SetAction(result =>
{
    if (!result.GetValue(roff)) return rootCommand.Parse(["--help"]).Invoke();

    static string Escape(string text) => text.Replace("\\", @"\e").Replace("-", @"\-");
    Console.WriteLine($"""
        .TH CONSOLEIMAGE 1 "{DateTime.UtcNow:yyyy-MM-dd}" "ConsoleImage {DisplayVersion()}"
        .SH NAME
        consoleimage \- render images, videos and documents in a terminal
        .SH SYNOPSIS
        .B consoleimage
        .I file-or-URL
        [options]
        .SH EXAMPLES
        .nf
        consoleimage photo.jpg
        consoleimage movie.mp4 --dual -w 100
        consoleimage movie.mp4 --subs whisper
        .fi
        .SH COMMANDS
        """);
    foreach (var command in rootCommand.Subcommands)
        Console.WriteLine($".TP\n.B {command.Name}\n{command.Description}");
    Console.WriteLine(".SH OPTIONS");
    foreach (var option in rootCommand.Options.Where(o => !o.Hidden))
    {
        var names = string.Join(", ", option.Aliases.Append(option.Name));
        var value = option.Arity.MaximumNumberOfValues > 0 ? " <value>" : "";
        Console.WriteLine($".TP\n.B {Escape(names)}{value}\n{Escape(option.Description ?? "")}");
    }
    return 0;
});
rootCommand.Subcommands.Add(manual);

rootCommand.SetAction(async (parseResult, cancellationToken) =>
{
    // Parse template options first
    var templatePath = parseResult.GetValue(cliOptions.Template);
    var saveTemplatePath = parseResult.GetValue(cliOptions.SaveTemplate);

    // Load user defaults from ~/.config/consoleimage/defaults.json (if it exists)
    // These act as fallback values — CLI flags and --template always take priority.
    var defaults = TemplateHelper.LoadUserDefaults();

    // Load template settings if specified (--template overrides defaults)
    TemplateSettings? template = null;

    if (!string.IsNullOrEmpty(templatePath))
    {
        template = TemplateHelper.Load(templatePath);
        if (template == null)
        {
            Console.Error.WriteLine($"Error: Could not load template from '{templatePath}'");
            return 1;
        }
    }

    // Merge: template on top of defaults (template wins where set)
    template = TemplateHelper.Merge(defaults, template);

    // Parse all option values
    // Command-line values take priority over templates, then parser defaults.
    T Setting<T>(Option<T> option, T? saved) where T : struct =>
        parseResult.GetResult(option) is { Implicit: false } || saved == null
            ? parseResult.GetValue(option) : saved.Value;

    var inputPath = parseResult.GetValue(cliOptions.Input);
    var input = !string.IsNullOrEmpty(inputPath) ? new FileInfo(inputPath) : null;
    var width = parseResult.GetValue(cliOptions.Width) ?? template?.Width;
    var height = parseResult.GetValue(cliOptions.Height) ?? template?.Height;
    var maxWidth = Setting(cliOptions.MaxWidth, template?.MaxWidth);
    var maxHeight = Setting(cliOptions.MaxHeight, template?.MaxHeight);
    // Parse time options (supports: seconds, mm:ss, hh:mm:ss, or -sm/-em/-dm for decimal minutes)
    var startStr = parseResult.GetValue(cliOptions.Start);
    var endStr = parseResult.GetValue(cliOptions.End);
    var durationStr = parseResult.GetValue(cliOptions.Duration);
    var startMinStr = parseResult.GetValue(cliOptions.StartMinutes);
    var endMinStr = parseResult.GetValue(cliOptions.EndMinutes);
    var durationMinStr = parseResult.GetValue(cliOptions.DurationMinutes);
    var startFrame = parseResult.GetValue(cliOptions.StartFrame);
    var endFrame = parseResult.GetValue(cliOptions.EndFrame);
    var durationFrames = parseResult.GetValue(cliOptions.DurationFrames);

    double? start = null, end = null, duration = null;
    try
    {
        // -ss/-sm take precedence (minutes override seconds if both specified)
        start = TimeParser.ParseMinutesNullable(startMinStr) ?? TimeParser.ParseNullable(startStr);
        end = TimeParser.ParseMinutesNullable(endMinStr) ?? TimeParser.ParseNullable(endStr);
        duration = TimeParser.ParseMinutesNullable(durationMinStr) ?? TimeParser.ParseNullable(durationStr);
    }
    catch (FormatException ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 1;
    }

    var speed = Setting(cliOptions.Speed, template?.Speed);
    var loop = Setting(cliOptions.Loop, template?.Loop);
    var noAnimate = parseResult.GetValue(cliOptions.NoAnimate);
    var fps = parseResult.GetValue(cliOptions.Fps) ?? template?.Fps;
    var frameStep = (parseResult.GetResult(cliOptions.FrameStep) is { Implicit: false } ? null : template?.FrameStep) ?? parseResult.GetValue(cliOptions.FrameStep) ?? "1";

    // --no-animate: show first frame only
    if (noAnimate)
    {
        loop = 1;
        durationFrames ??= 1;
    }

    var sampling = parseResult.GetValue(cliOptions.Sampling) ?? template?.Sampling;
    var sceneThreshold = Setting(cliOptions.SceneThreshold, template?.SceneThreshold);
    var explicitMode = parseResult.GetResult(cliOptions.Braille) is { Implicit: false } ||
                       parseResult.GetValue(cliOptions.Ascii) || parseResult.GetValue(cliOptions.Blocks) ||
                       parseResult.GetValue(cliOptions.Matrix) || parseResult.GetValue(cliOptions.Monochrome);
    var useAsciiOpt = parseResult.GetValue(cliOptions.Ascii) || (!explicitMode && template?.Ascii == true);
    var useBlocksOpt = parseResult.GetValue(cliOptions.Blocks) || (!explicitMode && template?.Blocks == true);

    var useMatrixOpt = parseResult.GetValue(cliOptions.Matrix) || (!explicitMode && template?.Matrix == true);
    var useMonochromeOpt = parseResult.GetValue(cliOptions.Monochrome) || (!explicitMode && template?.Monochrome == true);
    var modeOpt = parseResult.GetValue(cliOptions.Mode);
    var noColor = parseResult.GetValue(cliOptions.NoColor) || (template?.NoColor ?? false);

    // Resolve render mode: -m/--mode takes priority, then individual flags, then default (braille)
    bool useAscii, useBlocks, useBraille, useMatrix;
    if (!string.IsNullOrEmpty(modeOpt))
    {
        // Mode string specified - use that exclusively
        var modeLower = modeOpt.ToLowerInvariant();
        useAscii = modeLower == "ascii";
        useBlocks = modeLower == "blocks";
        useBraille = modeLower == "braille" || modeLower == "mono" || modeLower == "monochrome";
        useMatrix = modeLower == "matrix";
        // Monochrome mode = braille + no-color
        if (modeLower == "mono" || modeLower == "monochrome")
            noColor = true;
        if (!useAscii && !useBlocks && !useBraille && !useMatrix)
        {
            Console.Error.WriteLine($"Unknown mode '{modeOpt}'. Choose ascii, blocks, braille, mono or matrix.");
            return 1;
        }
    }
    else
    {
        // Use individual flags - braille is default unless other flags are set
        useAscii = useAsciiOpt;
        useBlocks = useBlocksOpt;
        useMatrix = useMatrixOpt;
        // --monochrome is shorthand for braille + no-color
        if (useMonochromeOpt)
        {
            useBraille = true;
            noColor = true;
        }
        else
        {
            // Braille is default, but --ascii, --blocks, or --matrix override it
            useBraille = !useAscii && !useBlocks && !useMatrix;
        }
    }

    // --no-color without --monochrome means greyscale ANSI output (grey ramp 232-255)
    // --monochrome means pure B&W (no ANSI color codes at all)
    var isMonochromeMode = useMonochromeOpt ||
                           (!string.IsNullOrEmpty(modeOpt) &&
                            (modeOpt.Equals("mono", StringComparison.OrdinalIgnoreCase) ||
                             modeOpt.Equals("monochrome", StringComparison.OrdinalIgnoreCase)));
    var useGreyscaleAnsi = noColor && !isMonochromeMode;

    var matrixColor = parseResult.GetValue(cliOptions.MatrixColor) ?? template?.MatrixColor;
    var matrixFullColor = parseResult.GetValue(cliOptions.MatrixFullColor) || (template?.MatrixFullColor ?? false);
    var matrixDensity = parseResult.GetValue(cliOptions.MatrixDensity) ?? template?.MatrixDensity;
    var matrixSpeed = parseResult.GetValue(cliOptions.MatrixSpeed) ?? template?.MatrixSpeed;
    var matrixAlphabet = parseResult.GetValue(cliOptions.MatrixAlphabet) ?? template?.MatrixAlphabet;
    // Color depth for terminal output
    var colorDepthStr = parseResult.GetValue(cliOptions.ColorDepthOpt);
    var colorDepth = colorDepthStr?.ToLowerInvariant() switch
    {
        "16" => ConsoleImage.Core.ColorDepth.Palette16,
        "256" => ConsoleImage.Core.ColorDepth.Palette256,
        _ => ConsoleImage.Core.ColorDepth.TrueColor
    };

    // Interlace (temporal super-resolution for braille)
    var interlace = parseResult.GetValue(cliOptions.Interlace);
    var interlaceFrames = parseResult.GetValue(cliOptions.InterlaceFrames);
    var interlaceSpread = parseResult.GetValue(cliOptions.InterlaceSpread);
    var interlaceFps = parseResult.GetValue(cliOptions.InterlaceFps);

    // Dual-color braille mode (combines braille resolution with block fill)
    var useDualColor = parseResult.GetValue(cliOptions.Dual);
    var dualStrategy = parseResult.GetValue(cliOptions.DualStrategy) ?? "value";

    var colorCount = parseResult.GetValue(cliOptions.Colors) ?? template?.Colors;
    var contrast = Setting(cliOptions.Contrast, template?.Contrast);
    var gamma = parseResult.GetValue(cliOptions.Gamma) ?? template?.Gamma;
    var charAspect = parseResult.GetValue(cliOptions.CharAspect) ?? template?.CharAspect;
    var charset = parseResult.GetValue(cliOptions.Charset) ?? template?.Charset;
    var preset = parseResult.GetValue(cliOptions.Preset) ?? template?.Preset;
    var buffer = Setting(cliOptions.Buffer, template?.Buffer);
    var noHwAccel = parseResult.GetValue(cliOptions.NoHwAccel) || (template?.NoHwAccel ?? false);
    var noAltScreen = parseResult.GetValue(cliOptions.NoAltScreen) || (template?.NoAltScreen ?? false);
    var ffmpegPath = parseResult.GetValue(cliOptions.FfmpegPath);
    var showInfo = parseResult.GetValue(cliOptions.Info);
    var calibrate = parseResult.GetValue(cliOptions.Calibrate);
    var saveCalibrationOpt = parseResult.GetValue(cliOptions.SaveCalibration);
    var showStatus = parseResult.GetValue(cliOptions.Status) || (template?.ShowStatus ?? false);
    var statusWidth = parseResult.GetValue(cliOptions.StatusWidth) ?? template?.StatusWidth;
    var gifFontSize = Setting(cliOptions.GifFontSize, template?.GifFontSize);
    var gifScale = Setting(cliOptions.GifScale, template?.GifScale);
    var gifColors = colorCount ?? template?.GifColors ?? 64;
    var gifFps = Setting(cliOptions.GifFps, template?.GifFps);
    var gifLength = parseResult.GetValue(cliOptions.GifLength);
    var gifFrames = parseResult.GetValue(cliOptions.GifFrames);
    var gifWidth = parseResult.GetValue(cliOptions.GifWidth);
    var gifHeight = parseResult.GetValue(cliOptions.GifHeight);
    var rawMode = parseResult.GetValue(cliOptions.Raw);
    var rawWidth = parseResult.GetValue(cliOptions.RawWidth);
    var rawHeight = parseResult.GetValue(cliOptions.RawHeight);
    var smartKeyframes = parseResult.GetValue(cliOptions.SmartKeyframes);
    var quality = parseResult.GetValue(cliOptions.Quality);
    var noAutoDownload = parseResult.GetValue(cliOptions.NoFfmpegDownload);
    var autoConfirmDownload = parseResult.GetValue(cliOptions.FfmpegYes);
    var output = parseResult.GetValue(cliOptions.Output);
    var noInvert = parseResult.GetValue(cliOptions.NoInvert) || (template?.NoInvert ?? false);
    var enableEdge = parseResult.GetValue(cliOptions.Edge) || (template?.EnableEdge ?? false);
    var bgThreshold = parseResult.GetValue(cliOptions.BgThreshold) ?? template?.BgThreshold;
    var darkBgThreshold = parseResult.GetValue(cliOptions.DarkBgThreshold) ?? template?.DarkBgThreshold;
    var autoBg = parseResult.GetValue(cliOptions.AutoBg) || (template?.AutoBg ?? false);
    var noParallel = parseResult.GetValue(cliOptions.NoParallel) || (template?.NoParallel ?? false);
    var noDither = parseResult.GetValue(cliOptions.NoDither);
    var noEdgeChars = parseResult.GetValue(cliOptions.NoEdgeChars);
    var jsonOutput = parseResult.GetValue(cliOptions.Json);
    var darkCutoff = parseResult.GetValue(cliOptions.DarkCutoff) ?? template?.DarkCutoff;
    var lightCutoff = parseResult.GetValue(cliOptions.LightCutoff) ?? template?.LightCutoff;
    var dejitter = parseResult.GetValue(cliOptions.Dejitter) || (template?.Dejitter ?? false);
    var colorThreshold = parseResult.GetValue(cliOptions.ColorThreshold) ?? template?.ColorThreshold;
    var debug = parseResult.GetValue(cliOptions.Debug);
    var showHash = parseResult.GetValue(cliOptions.Hash);

    // Subtitle options - unified: auto|off|<path>|yt|whisper|whisper+diarize
    var subsValue = parseResult.GetValue(cliOptions.Subs) ?? template?.Subs;
    var subtitleLang = (parseResult.GetResult(cliOptions.SubtitleLang) is { Implicit: false } ? null : template?.SubtitleLang) ?? parseResult.GetValue(cliOptions.SubtitleLang);
    var whisperModel = (parseResult.GetResult(cliOptions.WhisperModel) is { Implicit: false } ? null : template?.WhisperModel) ?? parseResult.GetValue(cliOptions.WhisperModel);
    var whisperThreads = parseResult.GetValue(cliOptions.WhisperThreads);
    var transcriptOnly = parseResult.GetValue(cliOptions.Transcript);
    var forceSubs = parseResult.GetValue(cliOptions.ForceSubs);
    var noEnhance = parseResult.GetValue(cliOptions.NoEnhance);
    var enhanceAudio = !noEnhance;

    // --force-subs without --subs implies --subs auto
    if (forceSubs && string.IsNullOrEmpty(subsValue))
        subsValue = "auto";
    var cookiesFromBrowser = parseResult.GetValue(cliOptions.CookiesFromBrowser);
    var cookiesFile = parseResult.GetValue(cliOptions.CookiesFile);
    var cacheVideo = parseResult.GetResult(cliOptions.CacheVideo) is { Implicit: false } && parseResult.GetValue(cliOptions.CacheVideo);
    var noCacheVideo = parseResult.GetValue(cliOptions.NoCacheVideo);
    var noWrite = parseResult.GetValue(cliOptions.NoWrite);

    // --no-write disables all caching and downloading (read-only mode)
    if (noWrite)
    {
        noCacheVideo = true;
        noAutoDownload = true;
        autoConfirmDownload = false;
        Console.Error.WriteLine("Read-only mode: caching and auto-downloads disabled");
    }

    // Markdown output options
    // --md alone auto-generates path from input (photo.jpg → photo.md)
    var markdownPath = parseResult.GetValue(cliOptions.Markdown);
    var markdownFormat = parseResult.GetValue(cliOptions.MarkdownFormat);
    var mdFlagSpecified = parseResult.Tokens.Any(t => t.Value is "--md" or "--markdown");
    if (mdFlagSpecified && string.IsNullOrEmpty(markdownPath))
    {
        // --md was specified without a path: auto-generate from input
        if (!string.IsNullOrEmpty(inputPath))
        {
            var mdExt = markdownFormat?.Equals("svg", StringComparison.OrdinalIgnoreCase) == true ? ".svg" : ".md";
            markdownPath = Path.ChangeExtension(inputPath, mdExt);
        }
        else
        {
            markdownPath = "output.md";
        }
    }

    // Slideshow mode
    var slideDelay = Setting(cliOptions.SlideDelay, template?.SlideDelay);
    var shuffle = parseResult.GetValue(cliOptions.Shuffle) || (template?.Shuffle ?? false);
    var recursive = parseResult.GetValue(cliOptions.Recursive) || (template?.Recursive ?? false);
    var sortBy = (parseResult.GetResult(cliOptions.SortBy) is { Implicit: false } ? null : template?.SortBy) ?? parseResult.GetValue(cliOptions.SortBy);
    var sortDescOpt = parseResult.GetValue(cliOptions.SortDesc) || (template?.SortDesc ?? false);
    var sortAscOpt = parseResult.GetValue(cliOptions.SortAsc);
    // --asc overrides --desc (default is descending/newest first)
    var sortDesc = sortAscOpt ? false : sortDescOpt;
    var videoPreview = Setting(cliOptions.VideoPreview, template?.VideoPreview);
    var gifLoop = parseResult.GetValue(cliOptions.GifLoop) || (template?.GifLoop ?? false);
    var hideSlideInfo = parseResult.GetValue(cliOptions.HideSlideInfo) || (template?.HideSlideInfo ?? false);

    // Parse unified output option - auto-detect format from extension
    var (outputAsJson, outputAsCompressed, jsonOutputPath, gifOutputPath) =
        rawMode && output != null && !output.StartsWith("gif:", StringComparison.OrdinalIgnoreCase)
            ? (false, false, null, output)
            : ParseOutputOption(transcriptOnly ? null : output);
    if (jsonOutput && output == null && !transcriptOnly) outputAsJson = true;
    if (gifOutputPath != null)
    {
        width = gifWidth ?? width;
        height = gifHeight ?? height;
        if (parseResult.GetResult(cliOptions.GifFps) is { Implicit: false }) fps = gifFps;
    }

    var outputGif = !string.IsNullOrEmpty(gifOutputPath) ? new FileInfo(gifOutputPath) : null;

    // Determine render mode for calibration value lookup
    var renderMode = RenderHelpers.GetRenderMode(useBraille, useBlocks, useMatrix);

    // Save template if requested
    if (!string.IsNullOrEmpty(saveTemplatePath))
    {
        var templateToSave = new TemplateSettings
        {
            // Dimensions
            Width = width,
            Height = height,
            MaxWidth = maxWidth != 120 ? maxWidth : null, // Only save if not default
            MaxHeight = maxHeight != 40 ? maxHeight : null,
            // Render mode
            Ascii = useAscii ? true : null,
            Blocks = useBlocks ? true : null,
            Braille = useBraille && !useMonochromeOpt ? true : null,
            Monochrome = useMonochromeOpt ? true : null,
            Matrix = useMatrix ? true : null,
            // Matrix options
            MatrixColor = matrixColor,
            MatrixFullColor = matrixFullColor ? true : null,
            MatrixDensity = matrixDensity,
            MatrixSpeed = matrixSpeed,
            MatrixAlphabet = matrixAlphabet,
            // Color/rendering
            NoColor = noColor ? true : null,
            Colors = colorCount,
            Contrast = contrast != 2.0f ? contrast : null,
            Gamma = gamma,
            CharAspect = charAspect,
            Charset = charset,
            Preset = preset,
            // Playback
            Speed = speed != 1.0f ? speed : null,
            Loop = loop != 1 ? loop : null,
            Fps = fps,
            FrameStep = frameStep != "1" ? frameStep : null,
            Sampling = sampling,
            SceneThreshold = sceneThreshold != 0 ? sceneThreshold : null,
            // Performance
            Buffer = buffer != 50 ? buffer : null,
            NoHwAccel = noHwAccel ? true : null,
            NoAltScreen = noAltScreen ? true : null,
            NoParallel = noParallel ? true : null,
            // Output
            ShowStatus = showStatus ? true : null,
            StatusWidth = statusWidth,
            // GIF output
            GifFontSize = gifFontSize != 10 ? gifFontSize : null,
            GifScale = gifScale != 1.0f ? gifScale : null,
            GifFps = gifFps,
            GifColors = gifColors != 64 ? gifColors : null,
            // Image adjustments
            NoInvert = noInvert ? true : null,
            EnableEdge = enableEdge ? true : null,
            BgThreshold = bgThreshold,
            DarkBgThreshold = darkBgThreshold,
            AutoBg = autoBg ? true : null,
            DarkCutoff = darkCutoff,
            LightCutoff = lightCutoff,
            // Temporal stability
            Dejitter = dejitter ? true : null,
            ColorThreshold = colorThreshold,
            // Subtitles
            Subs = subsValue,
            SubtitleLang = subtitleLang != "en" ? subtitleLang : null,
            WhisperModel = whisperModel,
            // Slideshow
            SlideDelay = slideDelay != 3.0f ? slideDelay : null,
            Shuffle = shuffle ? true : null,
            Recursive = recursive ? true : null,
            SortBy = sortBy,
            SortDesc = sortDesc ? true : null,
            VideoPreview = videoPreview,
            GifLoop = gifLoop ? true : null,
            HideSlideInfo = hideSlideInfo ? true : null
        };

        TemplateHelper.Save(templateToSave, saveTemplatePath);
        Console.WriteLine($"Template saved to: {saveTemplatePath}");
        return 0;
    }

    // Calibration mode - supports aspect ratio and gamma calibration per render mode
    // Tab switches between aspect ratio (circle test) and gamma (color test card)
    if (calibrate)
        return CalibrationHandler.Handle(
            useBraille, useBlocks, useMatrix,
            charAspect, gamma, savedCalibration,
            noColor, saveCalibrationOpt,
            width, height,
            false); // Start in aspect ratio mode by default

    // Compute effective gamma from explicit value or saved calibration
    // Dual cells fill the background, so they do not need the sparse-dot brightness boost.
    var effectiveGamma = useDualColor && useBraille && !noColor
        ? gamma ?? 1f
        : RenderHelpers.GetEffectiveGamma(gamma, savedCalibration, renderMode);

    // Input required for non-calibration modes (except Matrix mode which can run standalone)
    if (string.IsNullOrEmpty(inputPath))
    {
        // Matrix mode without input shows pure rain effect - just for fun!
        if (useMatrix)
        {
            var matrixOpts = RenderHelpers.BuildMatrixOptions(matrixColor, matrixFullColor, matrixDensity, matrixSpeed,
                matrixAlphabet);
            var pureRainOptions = new RenderOptions
            {
                Width = width,
                Height = height,
                MaxWidth = maxWidth,
                MaxHeight = maxHeight,
                CharacterAspectRatio = charAspect ?? 0.5f,
                UseColor = !noColor,
                UseGreyscaleAnsi = useGreyscaleAnsi
            };

            // Pure Matrix with GIF output
            if (outputGif != null)
                return await ImageHandler.HandlePureMatrixGifAsync(
                    pureRainOptions, matrixOpts, outputGif,
                    gifFontSize, gifScale, gifColors, loop, gifFps, gifLength, gifFrames, cancellationToken);

            // Pure Matrix to console display (space to pause)
            await ImageHandler.PlayPureMatrixAsync(pureRainOptions, matrixOpts, loop, speed, cancellationToken);
            return 0;
        }

        Console.Error.WriteLine(
            "Error: No input file specified. Use --calibrate for aspect ratio testing without a file.");
        return 1;
    }

    // Slideshow mode - for directories and glob patterns
    if (CliOptions.IsSlideshowInput(inputPath))
    {
        // Use smaller defaults for slideshow (50x30) unless user specified width/height
        var slideshowMaxWidth = width.HasValue ? maxWidth : Math.Min(maxWidth, 50);
        var slideshowMaxHeight = height.HasValue ? maxHeight : Math.Min(maxHeight, 30);

        var slideshowOptions = new SlideshowOptions
        {
            SlideDelay = slideDelay,
            Shuffle = shuffle,
            Recursive = recursive,
            SortBy = sortBy ?? "date",
            SortDesc = sortDesc,
            VideoPreview = videoPreview,
            GifLoop = gifLoop,
            HideStatus = hideSlideInfo,
            OutputPath = gifOutputPath,
            GifFontSize = gifFontSize,
            GifScale = gifScale,
            GifColors = gifColors,
            Width = width,
            Height = height,
            MaxWidth = slideshowMaxWidth,
            MaxHeight = slideshowMaxHeight,
            UseAscii = useAscii,
            UseBlocks = useBlocks,
            UseBraille = useBraille,
            UseMatrix = useMatrix,
            UseColor = !noColor,
            UseGreyscaleAnsi = useGreyscaleAnsi,
            Contrast = contrast,
            Gamma = effectiveGamma,
            CharAspect = charAspect,
            ShowStatus = showStatus,
            // Playback options
            Loop = loop,
            Speed = speed,
            // Subtitle options
            SubsValue = subsValue,
            SubtitleLang = subtitleLang ?? "en",
            // Performance
            NoDither = noDither,
            // Dual-color braille
            UseDualColor = useDualColor,
            DualColorStrategy = dualStrategy,
            // Calibration
            SavedCalibration = savedCalibration
        };
        return await SlideshowHandler.HandleAsync(inputPath, slideshowOptions, cancellationToken);
    }

    // Parse yt-dlp path option
    var ytdlpPath = parseResult.GetValue(cliOptions.YtdlpPath);

    // Check for YouTube URL first
    var isYouTube = YtdlpProvider.IsYouTubeUrl(inputPath);
    var isUrl = isYouTube || UrlHelper.IsUrl(inputPath);
    string inputFullPath;
    string? youtubeAudioUrl = null;
    string? tempFile = null;

    var (requestedSource, _, requestedDiarize) = ParseSubsOption(subsValue ?? (transcriptOnly ? "auto" : null));
    var language = subtitleLang ?? "en";
    var model = whisperModel ?? "base";
    string? whisperCache = null;
    SubtitleTrack? cachedWhisper = null;

    if (isYouTube)
    {
        inputPath = UrlHelper.NormalizeUrl(inputPath);
        Console.Error.WriteLine($"YouTube URL detected: {inputPath}");

        // Extract video ID for caching — checked BEFORE extraction so cached videos
        // start instantly without paying the ~15s yt-dlp page fetch.
        var videoId = YtdlpProvider.ExtractVideoId(inputPath);
        var cachedVideoPath = !noCacheVideo && videoId != null ? SubtitleResolver.GetCachedVideoPath(videoId) : null;
        var cacheHit = cachedVideoPath != null && SubtitleResolver.IsVideoCached(videoId!);
        var captionPath = !noCacheVideo && videoId != null ? TranscriptCache.CaptionPath(videoId, language) : null;
        var wantsCaptions = requestedSource is "auto" or "yt";
        var captions = wantsCaptions && !forceSubs ? await TranscriptCache.ReadAsync(captionPath, cancellationToken) : null;
        if (captions != null) Console.Error.WriteLine("Using cached YouTube captions.");
        if (!noCacheVideo && requestedSource is "auto" or "whisper")
        {
            whisperCache = TranscriptCache.WhisperPath(inputPath, model, language, enhanceAudio, requestedDiarize,
                start, duration);
            if (!forceSubs)
                cachedWhisper = await TranscriptCache.ReadWhisperAsync(whisperCache, inputPath, model, language,
                    enhanceAudio, requestedDiarize, start, duration, cancellationToken);
        }

        // A transcript hit must not require yt-dlp, FFmpeg, a model, or even a network connection.
        var needsMedia = !cacheHit && (!transcriptOnly || (captions == null && cachedWhisper == null));
        var needsCaptions = wantsCaptions && captions == null && cachedWhisper == null;
        if ((needsMedia || needsCaptions) && !YtdlpProvider.IsAvailable(ytdlpPath))
        {
            var (needsDownload, statusMsg, downloadUrl) = YtdlpProvider.GetDownloadStatus();

            if (needsDownload && downloadUrl != null)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine(statusMsg);
                Console.Error.WriteLine();

                // Auto-confirm if -y flag was passed
                if (!autoConfirmDownload)
                {
                    Console.Error.Write("Download yt-dlp now? [y/N]: ");
                    var response = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (response != "y" && response != "yes")
                    {
                        Console.Error.WriteLine();
                        Console.Error.WriteLine("Install yt-dlp manually:");
                        Console.Error.WriteLine("  Windows: winget install yt-dlp");
                        Console.Error.WriteLine("  macOS:   brew install yt-dlp");
                        Console.Error.WriteLine("  Linux:   pip install yt-dlp");
                        Console.Error.WriteLine();
                        Console.Error.WriteLine("Or use --ytdlp-path to specify location.");
                        return 1;
                    }
                }

                // Download yt-dlp
                var progress = new Progress<(string Status, double Progress)>(p =>
                {
                    Console.Error.Write($"\r{p.Status,-50}");
                });

                try
                {
                    ytdlpPath = await YtdlpProvider.DownloadAsync(progress, cancellationToken);
                    Console.Error.WriteLine();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"\nDownload failed: {ex.Message}");
                    return 1;
                }
            }
            else
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine(statusMsg);
                Console.Error.WriteLine();
                Console.Error.WriteLine("Install yt-dlp:");
                Console.Error.WriteLine("  Windows: winget install yt-dlp");
                Console.Error.WriteLine("  macOS:   brew install yt-dlp");
                Console.Error.WriteLine("  Linux:   pip install yt-dlp");
                Console.Error.WriteLine();
                Console.Error.WriteLine("Or use --ytdlp-path to specify location.");
                return 1;
            }
        }

        if (needsCaptions)
        {
            Console.Error.Write($"Checking for YouTube subtitles ({language})... ");
            var downloaded = await YtdlpProvider.DownloadSubtitlesAsync(inputPath,
                Path.Combine(Path.GetTempPath(), "consoleimage_subs"), language, ytdlpPath,
                cookiesFromBrowser, cookiesFile, cancellationToken);
            if (downloaded != null)
            {
                captions = await SubtitleParser.ParseAsync(downloaded, cancellationToken);
                await TranscriptCache.SaveAsync(captionPath, TranscriptCache.Segments(captions), false, cancellationToken);
            }
            Console.Error.WriteLine(captions == null ? "not available." : "found!");
        }
        if (wantsCaptions)
        {
            if (captions != null && transcriptOnly)
            {
                var track = captions;
                var effectiveStart = TimeSpan.FromSeconds(start ?? 0);
                var effectiveEnd = duration.HasValue
                    ? effectiveStart + TimeSpan.FromSeconds(duration.Value)
                    : TimeSpan.MaxValue;

                var selected = new List<TranscriptSegment>();
                foreach (var entry in track.Entries)
                {
                    // Filter by time range if specified
                    if (entry.EndTime < effectiveStart)
                        continue; // Subtitle ends before our start time
                    if (entry.StartTime > effectiveEnd)
                        break; // Subtitle starts after our end time (sorted list, so we can stop)

                    var displayStart = entry.StartTime < effectiveStart ? effectiveStart : entry.StartTime;
                    var displayEnd = entry.EndTime > effectiveEnd ? effectiveEnd : entry.EndTime;

                    if (displayEnd <= displayStart) continue;
                    selected.Add(new TranscriptSegment
                    {
                        StartSeconds = displayStart.TotalSeconds, EndSeconds = displayEnd.TotalSeconds,
                        Text = entry.Text.Trim()
                    });
                    var startTime = FormatTranscriptTime(displayStart);
                    var endTime = FormatTranscriptTime(displayEnd);
                    Console.WriteLine($"[{startTime} --> {endTime}] {entry.Text.Trim()}");
                }

                // Save to output file if specified
                if (!string.IsNullOrEmpty(output))
                {
                    if (output.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
                        await VttFormatter.WriteAsync(output, selected, false, cancellationToken);
                    else
                        await SrtFormatter.WriteAsync(output, selected, false, cancellationToken);
                    Console.Error.WriteLine($"Saved: {output}");
                }

                return 0;
            }

            if (captions == null && requestedSource == "yt")
            {
                Console.Error.WriteLine("YouTube subtitles not found. Use --subs whisper to generate with Whisper.");
                return 1;
            }
            subsValue = captions?.SourceFile ?? "whisper";
        }

        var ytMaxHeight = useBraille ? 480 : 360;
        if (!cacheHit && cacheVideo && cachedVideoPath != null && (!transcriptOnly || cachedWhisper == null))
        {
            Console.Error.WriteLine("Downloading YouTube video to cache...");
            SubtitleResolver.EnsureVideoCacheSpace();
            cacheHit = await YtdlpProvider.DownloadVideoAsync(inputPath, cachedVideoPath, ytMaxHeight,
                null, cookiesFromBrowser, cookiesFile, cancellationToken, ytdlpPath);
            if (!cacheHit)
            {
                Console.Error.WriteLine("Could not cache the video. Retry or use --no-cache to stream.");
                return 1;
            }
        }
        if (transcriptOnly && cachedWhisper != null)
        {
            inputFullPath = inputPath;
            input = new FileInfo("youtube.mp4");
        }
        else if (cacheHit)
        {
            // Cache exists - use it for instant playback (zero bandwidth, no yt-dlp run)
            Console.Error.WriteLine("  Using cached video (instant start)");
            inputFullPath = cachedVideoPath!;
            input = new FileInfo(cachedVideoPath!);
        }
        else
        {
            Console.Error.Write("Extracting video stream URL... ");

            // For ASCII rendering, we don't need high resolution - 480p is plenty
            // Pass start time to yt-dlp so it can use download-sections for efficient seeking
            var streamInfo = await YtdlpProvider.GetStreamInfoAsync(inputPath, ytdlpPath, ytMaxHeight, start,
                cookiesFromBrowser, cookiesFile, cancellationToken);

            if (streamInfo == null)
            {
                Console.Error.WriteLine("failed.");
                Console.Error.WriteLine("Could not extract video stream from YouTube URL.");
                return 1;
            }

            Console.Error.WriteLine("done.");
            Console.Error.WriteLine($"  Title: {streamInfo.Title}");

            // Stream directly for fast start
            inputFullPath = streamInfo.VideoUrl;
            youtubeAudioUrl = streamInfo.AudioUrl;
            input = new FileInfo("youtube.mp4");

            // Start background download for future replays (unless --no-cache)
            if (!transcriptOnly && !noCacheVideo && cachedVideoPath != null)
            {
                Console.Error.WriteLine("  Streaming (caching in background for next time)");

                // Ensure cache has space
                SubtitleResolver.EnsureVideoCacheSpace();

                YtdlpProvider.StartCacheDownload(inputPath, cachedVideoPath, ytMaxHeight,
                    cookiesFromBrowser, cookiesFile, ytdlpPath);
            }
        }
    }
    else if (isUrl)
    {
        inputPath = UrlHelper.NormalizeUrl(inputPath);
        Console.Error.WriteLine($"URL detected: {inputPath}");

        // For videos, FFmpeg streams directly - no download needed
        if (UrlHelper.IsLikelyVideo(inputPath))
        {
            Console.Error.WriteLine("Streaming video via FFmpeg...");
            inputFullPath = inputPath;
            var urlExt = UrlHelper.GetExtension(inputPath) ?? "mp4";
            input = new FileInfo($"stream.{urlExt}"); // Dummy for extension detection
        }
        // For images/GIFs, download to temp file first
        else
        {
            Console.Error.Write("Downloading... ");
            try
            {
                var ext = UrlHelper.GetExtension(inputPath) ?? "tmp";
                tempFile = Path.Combine(Path.GetTempPath(), $"consoleimage_{Guid.NewGuid()}.{ext}");

                using var stream = await UrlHelper.DownloadAsync(inputPath, (downloaded, total) =>
                {
                    if (total > 0)
                        Console.Error.Write($"\rDownloading: {downloaded * 100 / total}%   ");
                    else
                        Console.Error.Write($"\rDownloading: {downloaded / 1024}KB   ");
                }, cancellationToken);

                await using var fs = File.Create(tempFile);
                await stream.CopyToAsync(fs, cancellationToken);
                Console.Error.WriteLine("done.");

                inputFullPath = tempFile;
                input = new FileInfo(tempFile);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"failed: {ex.Message}");
                return 1;
            }
        }
    }
    else
    {
        // Local file - resolve path (handles AOT and mapped drives)
        input = new FileInfo(inputPath);
        var resolved = ResolveInputPath(inputPath, input);
        if (resolved == null)
            return 1;
        inputFullPath = resolved;
        input = new FileInfo(inputFullPath);
    }

    if (!isUrl && !noCacheVideo)
    {
        whisperCache = TranscriptCache.WhisperPath(inputFullPath, model, language, enhanceAudio, requestedDiarize,
            start, duration);
        if (!forceSubs && requestedSource is "whisper" or "auto")
            cachedWhisper = await TranscriptCache.ReadWhisperAsync(whisperCache, inputFullPath, model, language,
                enhanceAudio, requestedDiarize, start, duration, cancellationToken);
    }

    // Transcript-only mode: generate subtitles without video rendering
    // Works with local files, URLs, and YouTube (after URL resolution above)
    if (transcriptOnly)
    {
        // Use Whisper for transcription
        // Resolve FFmpeg path via FFmpegProvider (finds PATH, WinGet, cache, auto-downloads)
        var resolvedFfmpeg = ffmpegPath;
        if (cachedWhisper == null && string.IsNullOrEmpty(resolvedFfmpeg) && !noAutoDownload)
            try { resolvedFfmpeg = await FFmpegProvider.GetFFmpegPathAsync(ffmpegPath, null, cancellationToken); }
            catch { /* Will fail later with helpful message */ }

        var transcriptOpts = new TranscriptionHandler.TranscriptionOptions
        {
            InputPath = youtubeAudioUrl ?? inputFullPath,
            OutputPath = output ?? (isYouTube ? $"{YtdlpProvider.ExtractVideoId(inputPath) ?? "transcript"}.vtt" : null),
            CachePath = whisperCache,
            CachedTrack = cachedWhisper,
            Force = forceSubs,
            ModelSize = whisperModel ?? "base",
            Language = subtitleLang ?? "en",
            Diarize = subsValue?.Contains("diarize", StringComparison.OrdinalIgnoreCase) ?? false,
            Threads = whisperThreads,
            StreamToStdout = true, // Stream results to stdout
            Quiet = false, // Show progress on stderr
            EnhanceAudio = enhanceAudio,
            StartTime = start,
            Duration = duration,
            FfmpegPath = resolvedFfmpeg,
            NoAutoDownload = noAutoDownload
        };

        return await TranscriptionHandler.HandleAsync(transcriptOpts, cancellationToken);
    }

    // Determine JSON output path if needed
    if (outputAsJson && string.IsNullOrEmpty(jsonOutputPath))
        jsonOutputPath = Path.ChangeExtension(input.FullName, outputAsCompressed ? ".cidz" : ".json");

    // Route to appropriate handler based on file type
    var extension = input.Extension.ToLowerInvariant();

    // Document files (.json, .ndjson, .cidz)
    if (IsDocumentFile(extension, input.Name))
        return await DocumentHandler.HandleAsync(
            input.FullName, speed,
            parseResult.GetResult(cliOptions.Loop) is { Implicit: false } ? parseResult.GetValue(cliOptions.Loop) : template?.Loop,
            outputGif,
            gifFontSize, gifScale, gifColors, cancellationToken);

    // Raw mode for GIFs routes to VideoHandler (FFmpeg can extract frames)
    // This extracts actual video frames, not ASCII-rendered output
    if (extension == ".gif" && (rawMode || startFrame != null || endFrame != null ||
        start != null || end != null || duration != null || (!noAnimate && durationFrames != null) ||
        frameStep != "1" || fps != null))
    {
        // Fall through to VideoHandler below - FFmpeg handles GIFs
    }
    // Image files (jpg, png, gif, etc.) - normal rendering
    else if (IsImageFile(extension))
    {
        // Compute perceptual hash of source image if requested
        if (showHash)
        {
            try
            {
                using var hashImage = PixelImage.Load(input.FullName);
                var (hash, avgBrightness) = FrameHasher.ComputeHashWithBrightness(hashImage);
                Console.Error.WriteLine($"Hash: 0x{hash:X16}  Brightness: {avgBrightness}  ({input.Name})");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Hash error: {ex.Message}");
            }
        }

        // Get effective aspect ratio
        var effectiveAspect = RenderHelpers.GetEffectiveAspectRatio(charAspect, savedCalibration, renderMode);

        // Create render options
        var imageOptions = new RenderOptions
        {
            Width = width,
            Height = height,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            CharacterAspectRatio = effectiveAspect,
            ContrastPower = contrast,
            Gamma = effectiveGamma,
            UseColor = !noColor,
            Invert = !noInvert,
            CharacterSet = charset,
            CharacterSetPreset = preset,
            EnableEdgeDetection = enableEdge,
            EnableEdgeDirectionChars = !noEdgeChars,
            BackgroundThreshold = bgThreshold,
            DarkBackgroundThreshold = darkBgThreshold,
            AutoBackgroundSuppression = autoBg,
            EnableTemporalStability = dejitter,
            ColorStabilityThreshold = colorThreshold ?? RenderOptions.DefaultColorStabilityThreshold,
            UseParallelProcessing = !noParallel,
            LoopCount = loop,
            AnimationSpeedMultiplier = speed,
            ColorCount = colorCount,
            ColorDepth = colorDepth,
            UseGreyscaleAnsi = useGreyscaleAnsi,
            DisableBrailleDithering = noDither,
            DarkTerminalBrightnessThreshold = darkCutoff,
            LightTerminalBrightnessThreshold = lightCutoff,
            UseDualColor = useDualColor,
            DualColorStrategy = dualStrategy,
            TerminalBackground = ConsoleHelper.DetectTerminalBackground()
        };

        return await ImageHandler.HandleAsync(
            input, imageOptions, noAnimate, showInfo,
            useBlocks, useBraille,
            useMatrix, matrixColor, matrixFullColor,
            matrixDensity, matrixSpeed, matrixAlphabet,
            outputGif, gifFontSize, gifScale, gifColors,
            outputAsJson, jsonOutputPath,
            showStatus,
            markdownPath, markdownFormat,
            interlace, interlaceFrames, interlaceSpread, interlaceFps,
            gifFps, gifLength, gifFrames, statusWidth,
            cancellationToken);
    }

    // Load subtitles based on --subs value
    SubtitleTrack? subtitles = null;
    ChunkedTranscriber? chunkedTranscriber = null;
    var (subtitleSource, subtitleFilePath, diarize) = ParseSubsOption(subsValue);

    // Determine if this is playback mode (no output file) - enables streaming transcription
    var isPlaybackMode = outputGif == null && !outputAsJson && string.IsNullOrEmpty(jsonOutputPath);

    // Handle subtitle loading based on source type
    if (subtitleSource != "off")
    {
        // For "auto" in playback mode, resolve subtitles using priority order:
        // 1. Embedded text subtitles from video container (most reliable)
        // 2. External subtitle files (.srt/.vtt alongside video)
        // 3. Whisper transcription (last resort)
        var useStreamingWhisper = false;
        if (subtitleSource == "auto" && isPlaybackMode)
        {
            // 1. Try extracting embedded text subtitles from the video container
            var embeddedSubFile = await SubtitleResolver.ExtractEmbeddedSubtitlesAsync(
                inputFullPath, subtitleLang ?? "en", ct: cancellationToken);

            if (!string.IsNullOrEmpty(embeddedSubFile))
            {
                Console.Error.WriteLine($"Extracted embedded subtitles: {Path.GetFileName(embeddedSubFile)}");
                subtitles = await SubtitleParser.ParseAsync(embeddedSubFile, cancellationToken);
                Console.Error.WriteLine($"Loaded {subtitles.Count} subtitles");
            }
            else
            {
                // 2. Check for external subtitle files
                var localSubFile = SubtitleResolver.FindMatchingSubtitleFile(inputFullPath, subtitleLang ?? "en")
                                   ?? SubtitleResolver.FindSubtitleInMediaLibrary(inputFullPath);

                if (!string.IsNullOrEmpty(localSubFile))
                {
                    Console.Error.WriteLine($"Found subtitle file: {Path.GetFileName(localSubFile)}");
                    subtitles = await SubtitleParser.ParseAsync(localSubFile, cancellationToken);
                    Console.Error.WriteLine($"Loaded {subtitles.Count} subtitles");
                }
                else if (WhisperTranscriptionService.IsAvailable())
                {
                    // 3. No files or embedded subs found, use streaming Whisper
                    Console.Error.WriteLine("No subtitles found, using streaming transcription...");
                    useStreamingWhisper = true;
                }
                else
                {
                    Console.Error.WriteLine("Note: No subtitles found and Whisper not available.");
                }
            }
        }

        if ((subtitleSource == "whisper" || useStreamingWhisper) && cachedWhisper != null)
        {
            Console.Error.WriteLine($"Using cached transcription: {cachedWhisper.SourceFile}");
            subtitles = cachedWhisper;
            if (start is > 0)
                foreach (var entry in subtitles.Entries)
                {
                    entry.StartTime += TimeSpan.FromSeconds(start.Value);
                    entry.EndTime += TimeSpan.FromSeconds(start.Value);
                }
        }
        else if ((subtitleSource == "whisper" && isPlaybackMode) || useStreamingWhisper)
        {
            var effectiveStart = start ?? 0.0;

            // Check model availability and prompt if needed
            if (!EnsureWhisperModelOrPrompt(whisperModel ?? "base", subtitleLang ?? "en", autoConfirmDownload))
            {
                Console.Error.WriteLine(
                    "Whisper transcription unavailable. Use --no-subs to play without subtitles.");
                return 1;
            }

            Console.Error.WriteLine($"Starting live transcription with Whisper ({whisperModel ?? "base"})...");

            // Resolve FFmpeg for chunked transcription (same provider as video playback)
            string? chunkedFfmpeg = ffmpegPath;
            if (string.IsNullOrEmpty(chunkedFfmpeg) && !noAutoDownload)
                try { chunkedFfmpeg = await FFmpegProvider.GetFFmpegPathAsync(ffmpegPath, null, cancellationToken); }
                catch { /* ChunkedTranscriber will fall back to its own search */ }

            try
            {
                chunkedTranscriber = new ChunkedTranscriber(
                    youtubeAudioUrl ?? inputFullPath,
                    whisperModel ?? "base",
                    subtitleLang ?? "en",
                    15.0, // Smaller chunks for faster initial results
                    30.0, // Buffer 30s ahead of playback
                    effectiveStart, // Start from --ss position
                    enhanceAudio, // FFmpeg audio preprocessing filters
                    chunkedFfmpeg); // Pre-resolved FFmpeg path

                // Hook up progress events for visual feedback (only during initial setup)
                var showProgress = true;
                chunkedTranscriber.OnProgress += (seconds, status) =>
                {
                    if (showProgress)
                        Console.Error.Write($"\r{status,-60}");
                };

                // Initialize whisper (downloads model if needed)
                var downloadProgress = new Progress<(long downloaded, long total, string status)>(p =>
                {
                    if (p.total > 0)
                    {
                        var pct = (int)(p.downloaded * 100 / p.total);
                        Console.Error.Write($"\r{p.status} ({pct}%)          ");
                    }
                    else
                    {
                        Console.Error.Write($"\r{p.status}          ");
                    }
                });
                await chunkedTranscriber.StartAsync(downloadProgress, cancellationToken);
                Console.Error.WriteLine();

                // Buffer just the initial chunk (15s) before starting playback
                // Background transcription will catch up during playback
                await chunkedTranscriber.EnsureTranscribedUpToAsync(effectiveStart + 15.0, cancellationToken);
                Console.Error.WriteLine("\rInitial buffer ready, starting playback...                    ");

                // Disable progress output before starting playback (would interfere with video display)
                showProgress = false;

                // Start background transcription to buffer ahead
                chunkedTranscriber.StartBackgroundTranscription();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Clear any progress line remnants (pad with spaces to overwrite)
                Console.Error.Write($"\r{new string(' ', Math.Min(Console.WindowWidth, 120))}\r");

                // Check if this is a missing native library issue
                if (ex.Message.Contains("native library", StringComparison.OrdinalIgnoreCase) ||
                    ex.InnerException is FileNotFoundException)
                {
                    Console.Error.WriteLine("Whisper native library could not be loaded.");
                    if (ex.InnerException != null)
                        Console.Error.WriteLine($"  Detail: {ex.InnerException.Message}");
                }
                else
                {
                    Console.Error.WriteLine($"Whisper transcription failed: {ex.Message}");
                }
                Console.Error.WriteLine("Continuing without subtitles. Try --subs auto for embedded subtitles.");
                chunkedTranscriber = null;
            }
        }
        else if (subtitles == null)
        {
            // For file sources or output mode (not already loaded), use full batch transcription
            subtitles = await LoadSubtitlesAsync(
                subtitleSource, subtitleFilePath, youtubeAudioUrl ?? inputFullPath, subtitleLang ?? "en",
                whisperModel ?? "base", whisperThreads, diarize, start, duration, autoConfirmDownload, enhanceAudio,
                ffmpegPath, whisperCache, forceSubs, cancellationToken);
        }
    }

    // Video files - requires FFmpeg
    // Default width for braille video is 50 (more CPU intensive)
    var videoWidth = width ?? (useBraille ? 50 : null);

    var videoOpts = new VideoHandlerOptions
    {
        // Output
        OutputGif = outputGif,
        OutputAsJson = outputAsJson,
        OutputAsCompressed = outputAsCompressed,
        JsonOutputPath = jsonOutputPath,

        // Dimensions (braille defaults to 50 wide for performance)
        Width = videoWidth,
        Height = height,
        MaxWidth = videoWidth ?? maxWidth,
        MaxHeight = maxHeight,

        // Time range
        StartFrame = startFrame,
        EndFrame = endFrame,
        DurationFrames = durationFrames,
        ColorDepth = colorDepth,
        Start = start,
        End = end,
        Duration = duration,

        // Playback
        Speed = speed,
        Loop = loop,
        Fps = fps,
        FrameStep = frameStep,
        Sampling = sampling,
        SceneThreshold = sceneThreshold,

        // Render modes
        Matrix = useMatrix
            ? RenderHelpers.BuildMatrixOptions(matrixColor, matrixFullColor, matrixDensity, matrixSpeed, matrixAlphabet)
            : null,
        UseBlocks = useBlocks,
        UseBraille = useBraille,

        // Color/rendering
        NoColor = noColor,
        UseGreyscaleAnsi = useGreyscaleAnsi,
        ColorCount = colorCount,
        Contrast = contrast,
        Gamma = effectiveGamma,
        CharAspect = charAspect,
        Charset = charset,
        Preset = preset,
        SavedCalibration = savedCalibration,

        // Performance
        Buffer = buffer,
        NoHwAccel = noHwAccel,
        NoAltScreen = noAltScreen,
        NoParallel = noParallel,
        NoDither = noDither,
        NoEdgeChars = noEdgeChars,

        // FFmpeg
        FfmpegPath = ffmpegPath,
        NoAutoDownload = noAutoDownload,
        AutoConfirmDownload = autoConfirmDownload,

        // Info/status
        ShowInfo = showInfo,
        ShowStatus = showStatus,
        StatusWidth = statusWidth,

        // GIF output
        GifFontSize = gifFontSize,
        GifScale = gifScale,
        GifColors = gifColors,
        GifLength = gifLength,
        GifFrames = gifFrames,

        // Raw/extract
        RawMode = rawMode,
        RawWidth = rawWidth,
        RawHeight = rawHeight,
        SmartKeyframes = smartKeyframes,
        Quality = quality,

        // Image adjustments
        NoInvert = noInvert,
        EnableEdge = enableEdge,
        BgThreshold = bgThreshold,
        DarkBgThreshold = darkBgThreshold,
        AutoBg = autoBg,
        DarkCutoff = darkCutoff,
        LightCutoff = lightCutoff,

        // Temporal stability
        Dejitter = dejitter,
        ColorThreshold = colorThreshold,

        // Dual-color braille
        UseDualColor = useDualColor,
        DualColorStrategy = dualStrategy,

        // Subtitles - use live transcriber if available, otherwise static subtitles
        Subtitles = subtitles,
        LiveSubtitleProvider = chunkedTranscriber,

        // Debug
        DebugMode = debug
    };

    try
    {
        var result = await VideoHandler.HandleAsync(inputFullPath, input, videoOpts, cancellationToken);

        // A stopped stream or a seek must never replace a complete transcript.
        if (whisperCache != null && start.GetValueOrDefault() == 0 && duration == null &&
            chunkedTranscriber is { IsComplete: true, HasGaps: false, Track.HasEntries: true })
            await TranscriptCache.SaveAsync(whisperCache, TranscriptCache.Segments(chunkedTranscriber.Track),
                false, CancellationToken.None);

        return result;
    }
    finally
    {
        // Clean up chunked transcriber
        if (chunkedTranscriber != null) await chunkedTranscriber.DisposeAsync();

        // Clean up temp file if we created one
        if (tempFile != null && File.Exists(tempFile))
            try
            {
                File.Delete(tempFile);
            }
            catch
            {
            }
    }
});

return await rootCommand.Parse(args).InvokeAsync();

// === Helper Functions ===

static (bool outputAsJson, bool outputAsCompressed, string? jsonOutputPath, string? gifOutputPath)
    ParseOutputOption(string? output)
{
    if (string.IsNullOrEmpty(output))
        return (false, false, null, null);

    // Check for explicit format prefixes first
    if (output.Equals("json", StringComparison.OrdinalIgnoreCase))
        return (true, true, null, null);

    if (output.StartsWith("json:", StringComparison.OrdinalIgnoreCase))
    {
        var path = output[5..];
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            path = path[..^5] + ".cidz";
        return (true, true, path, null);
    }

    if (output.StartsWith("raw:", StringComparison.OrdinalIgnoreCase) ||
        output.StartsWith("uncompressed:", StringComparison.OrdinalIgnoreCase))
    {
        var prefixLen = output.StartsWith("raw:") ? 4 : 13;
        return (true, false, output[prefixLen..], null);
    }

    if (output.Equals("gif", StringComparison.OrdinalIgnoreCase))
        return (false, false, null, null);

    if (output.StartsWith("gif:", StringComparison.OrdinalIgnoreCase))
        return (false, false, null, output[4..]);

    if (output.Equals("cidz", StringComparison.OrdinalIgnoreCase) ||
        output.Equals("compressed", StringComparison.OrdinalIgnoreCase))
        return (true, true, null, null);

    if (output.StartsWith("cidz:", StringComparison.OrdinalIgnoreCase))
        return (true, true, output[5..], null);

    // Auto-detect from extension
    if (output.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        return (false, false, null, output);

    if (output.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        return (true, false, output, null);

    if (output.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase))
        return (true, false, output, null);

    if (output.EndsWith(".cidz", StringComparison.OrdinalIgnoreCase) ||
        output.EndsWith(".cid.7z", StringComparison.OrdinalIgnoreCase))
        return (true, true, output, null);

    // Unknown extension - warn and default to GIF
    Console.Error.WriteLine(
        $"Warning: Unknown output format for '{output}'. Use .gif for GIF, .cidz for compressed JSON.");
    Console.Error.WriteLine("Assuming GIF output. Use 'json:path' for compressed, 'raw:path.json' for uncompressed.");
    var gifPath = output.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? output : output + ".gif";
    return (false, false, null, gifPath);
}

static string? ResolveInputPath(string inputPath, FileInfo input)
{
    // Expand ~ (quoted/scripted paths bypass shell expansion; Windows users
    // are unaffected — "~" isn't a Windows path convention)
    var inputFullPath = ExpandTilde(inputPath);

    if (!File.Exists(inputFullPath))
        inputFullPath = input.FullName;

    if (!File.Exists(inputFullPath))
    {
        Console.Error.WriteLine($"Error: File not found: {inputPath}");
        Console.Error.WriteLine();
        Console.Error.WriteLine("Troubleshooting:");
        Console.Error.WriteLine($"  Original path: {inputPath}");
        Console.Error.WriteLine($"  Resolved path: {input.FullName}");

        if (inputPath.Length >= 2 && inputPath[1] == ':')
        {
            var driveLetter = char.ToUpper(inputPath[0]);
            if (driveLetter >= 'D')
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"  Drive {driveLetter}: may be a mapped network drive.");
                Console.Error.WriteLine(
                    "  Mapped drives are user-specific and may not be accessible in some contexts.");
                Console.Error.WriteLine(
                    "  Try using the full UNC path instead (e.g., \\\\server\\share\\path\\file.mkv)");
            }
        }

        var dir = Path.GetDirectoryName(inputFullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            var dirExists = false;
            try
            {
                dirExists = Directory.Exists(dir);
            }
            catch
            {
            }

            Console.Error.WriteLine($"  Directory exists: {dirExists}");
        }

        return null;
    }

    return inputFullPath;
}

static string ExpandTilde(string path)
{
    if (string.IsNullOrEmpty(path)) return path;
    if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    if (path.StartsWith("~/") || path.StartsWith("~\\"))
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
    return path;
}

static string FormatTranscriptTime(TimeSpan ts)
{
    return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
}

static bool IsDocumentFile(string extension, string fileName)
{
    return extension == ".json" ||
           extension == ".ndjson" ||
           extension == ".cidz" ||
           extension == ".7z" ||
           fileName.EndsWith(".cid.7z", StringComparison.OrdinalIgnoreCase);
}

static bool IsImageFile(string extension)
{
    return extension is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tiff" or ".tif";
}

// Easter egg: play embedded Star Wars animation
static async Task PlayEasterEggAsync()
{
    try
    {
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("ConsoleImage.star_wars.json");
        if (stream == null) return;

        // Load JSON directly from embedded resource
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync();
        var doc = ConsoleImageDocument.FromJson(json);
        if (doc == null || doc.Frames.Count == 0) return;

        // Play with cancellation on any key press
        using var cts = new CancellationTokenSource();

        // Start playback
        var player = new UnifiedPlayer(doc, new UnifiedPlayerOptions
        {
            UseAltScreen = true,
            LoopCountOverride = 1
        });

        // Start key listener only if we have interactive console
        Task? keyTask = null;
        if (!Console.IsInputRedirected)
            keyTask = Task.Run(() =>
            {
                try
                {
                    Console.ReadKey(true);
                    cts.Cancel();
                }
                catch
                {
                }
            });

        // Play the animation
        try
        {
            await player.PlayAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
        }

        // Cancel key listener if still running
        cts.Cancel();
    }
    catch
    {
        // Silently ignore any errors with easter egg
    }
}

// === Subtitle handling ===

// Subtitle source types: "off", "file", "yt", "whisper", "auto"
static (string source, string? path, bool diarize) ParseSubsOption(string? value)
{
    if (string.IsNullOrEmpty(value))
        return ("off", null, false);

    var lower = value.ToLowerInvariant();

    // Check for explicit keywords
    if (lower is "off" or "no" or "none" or "disable")
        return ("off", null, false);

    if (lower is "auto")
        return ("auto", null, false);

    if (lower is "yt" or "youtube")
        return ("yt", null, false);

    if (lower is "whisper")
        return ("whisper", null, false);

    if (lower is "whisper+diarize" or "whisper+diarization")
        return ("whisper", null, true);

    // Otherwise treat as file path
    return ("file", value, false);
}

static async Task<SubtitleTrack?> LoadSubtitlesAsync(
    string source,
    string? filePath,
    string inputPath,
    string lang,
    string whisperModel,
    int? whisperThreads,
    bool diarize,
    double? startTime,
    double? duration,
    bool autoConfirm,
    bool enhanceAudio,
    string? ffmpegPath,
    string? cachePath,
    bool force,
    CancellationToken ct)
{
    try
    {
        switch (source)
        {
            case "file":
                if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
                {
                    var track = await SubtitleParser.ParseAsync(filePath, ct);
                    Console.Error.WriteLine($"Loaded {track.Count} subtitles from {Path.GetFileName(filePath)}");
                    return track;
                }

                Console.Error.WriteLine($"Warning: Subtitle file not found: {filePath}");
                return null;

            case "whisper":
                return await TranscribeWithWhisperAsync(inputPath, lang, whisperModel, whisperThreads, diarize,
                    startTime, duration, autoConfirm, enhanceAudio, ffmpegPath, cachePath, force, ct);

            case "auto":
                // Auto mode priority:
                // 1. Embedded text subtitles in video container (most reliable)
                // 2. External subtitle files (video.srt, video.en.srt)
                // 3. Fall back to Whisper transcription

                // 1. Check for embedded subtitles first (most reliable for video files)
                var embeddedSubPath = await SubtitleResolver.ExtractEmbeddedSubtitlesAsync(
                    inputPath, lang, ct: ct);

                if (!string.IsNullOrEmpty(embeddedSubPath))
                {
                    Console.Error.WriteLine($"Extracted embedded subtitles: {Path.GetFileName(embeddedSubPath)}");
                    var embeddedTrack = await SubtitleParser.ParseAsync(embeddedSubPath, ct);
                    Console.Error.WriteLine($"Loaded {embeddedTrack.Count} subtitles");
                    return embeddedTrack;
                }

                // 2. Search for external subtitle files
                var localSubFile = SubtitleResolver.FindMatchingSubtitleFile(inputPath, lang)
                                   ?? SubtitleResolver.FindSubtitleInMediaLibrary(inputPath);

                if (!string.IsNullOrEmpty(localSubFile))
                {
                    Console.Error.WriteLine($"Found subtitle file: {Path.GetFileName(localSubFile)}");
                    var localTrack = await SubtitleParser.ParseAsync(localSubFile, ct);
                    Console.Error.WriteLine($"Loaded {localTrack.Count} subtitles");
                    return localTrack;
                }

                // 3. Fall back to Whisper
                if (WhisperTranscriptionService.IsAvailable())
                {
                    Console.Error.WriteLine("No subtitles found, using Whisper transcription...");
                    return await TranscribeWithWhisperAsync(inputPath, lang, whisperModel, whisperThreads, diarize,
                        startTime, duration, autoConfirm, enhanceAudio, ffmpegPath, cachePath, force, ct);
                }

                Console.Error.WriteLine(
                    "Note: No subtitles found and Whisper not available. Run: consoleimage transcribe --help");
                return null;

            default:
                return null;
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Warning: Failed to load subtitles: {ex.Message}");
        return null;
    }
}

/// <summary>
/// Check if Whisper runtime and model are available, prompt to download if not.
/// Returns true if ready, false if user declined.
/// </summary>
static async Task<bool> EnsureWhisperReadyAsync(string model, string lang, bool autoConfirm, CancellationToken ct)
{
    var needsDownload = new List<(string name, int sizeMB)>();

    // Check runtime
    if (!WhisperRuntimeDownloader.IsRuntimeAvailable())
    {
        var (rid, runtimeSize) = WhisperRuntimeDownloader.GetRuntimeInfo();
        needsDownload.Add(($"Whisper runtime ({rid})", runtimeSize));
    }

    // Check model
    if (!WhisperModelDownloader.IsModelCached(model, lang))
    {
        var (fileName, modelSize) = WhisperModelDownloader.GetModelInfo(model, lang);
        needsDownload.Add((fileName, modelSize));
    }

    if (needsDownload.Count == 0)
    {
        // Configure runtime path in case it was downloaded previously
        WhisperRuntimeDownloader.ConfigureRuntimePath();
        return true;
    }

    // Show what needs to be downloaded
    var totalSize = needsDownload.Sum(x => x.sizeMB);
    Console.Error.WriteLine("Whisper components not found locally:");
    foreach (var (name, size) in needsDownload)
        Console.Error.WriteLine($"  - {name} (~{size}MB)");
    Console.Error.WriteLine($"Total download: ~{totalSize}MB");

    if (!autoConfirm)
    {
        Console.Error.Write("Download now? [y/N] ");
        var response = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (response is not ("y" or "yes"))
        {
            Console.Error.WriteLine("Transcription cancelled. Use -y to auto-download.");
            return false;
        }
    }
    else
    {
        Console.Error.WriteLine("Auto-downloading (--yes flag)...");
    }

    // Download runtime if needed
    if (!WhisperRuntimeDownloader.IsRuntimeAvailable())
    {
        var progress = new Progress<(long downloaded, long total, string status)>(p =>
            Console.Error.WriteLine(p.status));

        var success = await WhisperRuntimeDownloader.EnsureRuntimeAsync(progress, ct);
        if (!success)
        {
            Console.Error.WriteLine("Failed to download Whisper runtime.");
            return false;
        }

        WhisperRuntimeDownloader.ConfigureRuntimePath();
    }

    // Model will be downloaded by WhisperTranscriptionService
    return true;
}

// Legacy sync wrapper for compatibility
static bool EnsureWhisperModelOrPrompt(string model, string lang, bool autoConfirm)
{
    return EnsureWhisperReadyAsync(model, lang, autoConfirm, CancellationToken.None)
        .GetAwaiter().GetResult();
}

static async Task<SubtitleTrack?> TranscribeWithWhisperAsync(
    string inputPath,
    string lang,
    string model,
    int? threads,
    bool diarize,
    double? startTime,
    double? duration,
    bool autoConfirm,
    bool enhanceAudio,
    string? ffmpegPath,
    string? cachePath,
    bool force,
    CancellationToken ct)
{
    // Check model availability and prompt if needed
    if (!EnsureWhisperModelOrPrompt(model, lang, autoConfirm))
        return null;

    Console.Error.WriteLine($"Transcribing with Whisper ({model})...");

    // Create temp output file
    var tempVtt = Path.Combine(Path.GetTempPath(), $"consoleimage_sub_{Guid.NewGuid():N}.vtt");

    try
    {
        // Resolve FFmpeg if not already provided
        var resolvedFfmpeg = ffmpegPath;
        if (string.IsNullOrEmpty(resolvedFfmpeg))
            try { resolvedFfmpeg = await FFmpegProvider.GetFFmpegPathAsync(null, null, ct); }
            catch { /* Will fail later with helpful message */ }

        var opts = new TranscriptionHandler.TranscriptionOptions
        {
            InputPath = inputPath,
            OutputPath = tempVtt,
            CachePath = cachePath,
            Force = force,
            ModelSize = model,
            Language = lang,
            Diarize = diarize,
            Threads = threads,
            StartTime = startTime,
            Duration = duration,
            EnhanceAudio = enhanceAudio,
            FfmpegPath = resolvedFfmpeg
        };

        var result = await TranscriptionHandler.HandleAsync(opts, ct);
        if (result != 0 || !File.Exists(tempVtt))
        {
            Console.Error.WriteLine("Whisper transcription failed.");
            return null;
        }

        var track = await SubtitleParser.ParseAsync(tempVtt, ct);

        // Offset subtitle times if we extracted a time range
        // (Whisper sees times relative to extracted audio, but we need original video timeline)
        if (startTime.HasValue && startTime.Value > 0)
        {
            var offset = TimeSpan.FromSeconds(startTime.Value);
            foreach (var entry in track.Entries)
            {
                entry.StartTime += offset;
                entry.EndTime += offset;
            }
        }

        Console.Error.WriteLine($"Transcribed {track.Count} segments");

        // Debug: show subtitle time range
        if (track.Entries.Count > 0)
        {
            var first = track.Entries.First();
            var last = track.Entries.Last();
            Console.Error.WriteLine(
                $"Subtitle range: {first.StartTime:mm\\:ss\\.ff} - {last.EndTime:mm\\:ss\\.ff} (relative to extraction start)");
        }

        return track;
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // Clear any progress line remnants
        try { Console.Error.Write($"\r{new string(' ', Math.Min(Console.WindowWidth, 120))}\r"); } catch { }

        if (ex.InnerException is FileNotFoundException ||
            ex.Message.Contains("native library", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Whisper native library could not be loaded.");
            if (ex.InnerException != null)
                Console.Error.WriteLine($"  Detail: {ex.InnerException.Message}");
        }
        else
        {
            Console.Error.WriteLine($"Whisper transcription failed: {ex.Message}");
        }
        return null;
    }
    finally
    {
        if (File.Exists(tempVtt))
            try
            {
                File.Delete(tempVtt);
            }
            catch
            {
            }
    }
}

// === Transcribe subcommand ===

static Command CreateTranscribeSubcommand()
{
    var inputArg = new Argument<string>("input") { Description = "Input video or audio file" };

    var outputOpt = new Option<string?>("--output") { Description = "Output file (default: input.vtt)" };
    outputOpt.Aliases.Add("-o");

    var modelOpt = new Option<string>("--model") { Description = "Whisper model: tiny, base, small, medium, large" };
    modelOpt.DefaultValueFactory = _ => "base";
    modelOpt.Aliases.Add("-m");

    var langOpt = new Option<string>("--lang") { Description = "Language code (en, es, ja, etc.) or 'auto'" };
    langOpt.DefaultValueFactory = _ => "en";
    langOpt.Aliases.Add("-l");

    var diarizeOpt = new Option<bool>("--diarize") { Description = "Enable speaker diarization" };
    diarizeOpt.Aliases.Add("-d");

    var threadsOpt = new Option<int?>("--threads") { Description = "CPU threads (default: half available)" };
    threadsOpt.Aliases.Add("-t");

    var urlOpt = new Option<string?>("--whisper-url") { Description = "Custom Whisper API URL (for hosted servers)" };

    var streamOpt = new Option<bool>("--stream") { Description = "Stream transcript text to stdout as generated" };
    streamOpt.Aliases.Add("-s");

    var quietOpt = new Option<bool>("--quiet")
        { Description = "Suppress progress messages (output only transcribed text)" };
    quietOpt.Aliases.Add("-q");

    var noEnhanceOpt = new Option<bool>("--no-enhance")
        { Description = "Disable FFmpeg audio preprocessing filters" };

    var refreshOpt = new Option<bool>("--force-subs") { Description = "Refresh the cached transcript" };
    refreshOpt.Aliases.Add("--force-transcribe");
    var bypassOpt = new Option<bool>("--no-cache") { Description = "Bypass the transcript cache" };
    var cmd = new Command("transcribe", "Generate subtitles from video/audio using Whisper");
    cmd.Arguments.Add(inputArg);
    cmd.Options.Add(outputOpt);
    cmd.Options.Add(modelOpt);
    cmd.Options.Add(langOpt);
    cmd.Options.Add(diarizeOpt);
    cmd.Options.Add(threadsOpt);
    cmd.Options.Add(urlOpt);
    cmd.Options.Add(streamOpt);
    cmd.Options.Add(quietOpt);
    cmd.Options.Add(noEnhanceOpt);
    cmd.Options.Add(refreshOpt);
    cmd.Options.Add(bypassOpt);

    cmd.SetAction(async (parseResult, ct) =>
    {
        var input = parseResult.GetValue(inputArg);
        var output = parseResult.GetValue(outputOpt);
        var model = parseResult.GetValue(modelOpt);
        var lang = parseResult.GetValue(langOpt);
        var diarize = parseResult.GetValue(diarizeOpt);
        var threads = parseResult.GetValue(threadsOpt);
        var whisperUrl = parseResult.GetValue(urlOpt);
        var stream = parseResult.GetValue(streamOpt);
        var quiet = parseResult.GetValue(quietOpt);
        var noEnhance = parseResult.GetValue(noEnhanceOpt);

        if (string.IsNullOrEmpty(input))
        {
            Console.Error.WriteLine("Error: Input file required");
            return 1;
        }

        // Allow URLs (YouTube, etc.) - don't check File.Exists for them
        var isUrl = input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    input.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!isUrl && !File.Exists(input))
        {
            Console.Error.WriteLine($"Error: File not found: {input}");
            return 1;
        }

        // If whisper URL specified, use remote API instead
        if (!string.IsNullOrEmpty(whisperUrl))
            return await TranscribeWithRemoteApiAsync(input, output, lang ?? "en", whisperUrl, ct);

        // Resolve FFmpeg via FFmpegProvider for audio extraction
        string? resolvedFfmpeg = null;
        try { resolvedFfmpeg = await FFmpegProvider.GetFFmpegPathAsync(null, null, ct); }
        catch { /* Will fail later with helpful message */ }

        var opts = new TranscriptionHandler.TranscriptionOptions
        {
            InputPath = input,
            CachePath = parseResult.GetValue(bypassOpt) ? null :
                TranscriptCache.WhisperPath(input, model ?? "base", lang ?? "en", !noEnhance, diarize),
            Force = parseResult.GetValue(refreshOpt),
            OutputPath = output,
            ModelSize = model ?? "base",
            Language = lang ?? "en",
            Diarize = diarize,
            Threads = threads,
            StreamToStdout = stream,
            Quiet = quiet,
            EnhanceAudio = !noEnhance,
            FfmpegPath = resolvedFfmpeg
        };

        return await TranscriptionHandler.HandleAsync(opts, ct);
    });

    return cmd;
}

static async Task<int> TranscribeWithRemoteApiAsync(
    string input,
    string? output,
    string lang,
    string whisperUrl,
    CancellationToken ct)
{
    Console.Error.WriteLine($"Using remote Whisper API: {whisperUrl}");

    // Determine output path
    output ??= Path.ChangeExtension(input, ".vtt");

    try
    {
        using var client = new HttpClient();
        client.Timeout = TimeSpan.FromMinutes(30); // Long timeout for transcription

        // Prepare multipart form data
        using var form = new MultipartFormDataContent();
        await using var fileStream = File.OpenRead(input);
        var fileContent = new StreamContent(fileStream);
        form.Add(fileContent, "file", Path.GetFileName(input));
        form.Add(new StringContent(lang), "language");
        form.Add(new StringContent("vtt"), "response_format");

        Console.Error.WriteLine("Uploading and transcribing...");
        var response = await client.PostAsync(whisperUrl, form, ct);

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            Console.Error.WriteLine($"API error: {response.StatusCode} - {error}");
            return 1;
        }

        var vttContent = await response.Content.ReadAsStringAsync(ct);
        await File.WriteAllTextAsync(output, vttContent, ct);
        Console.Error.WriteLine($"Saved: {output}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Remote transcription failed: {ex.Message}");
        return 1;
    }
}

// === Tools subcommand ===

static Command CreateToolsSubcommand()
{
    var verifyOpt = new Option<bool>("--verify") { Description = "Test download URLs are reachable" };
    var clearCacheOpt = new Option<bool>("--clear-cache") { Description = "Clear all downloaded tool caches" };
    var redownloadOpt = new Option<bool>("--redownload") { Description = "Clear caches and re-download everything" };

    var cmd = new Command("tools", "Check status of required tools (FFmpeg, yt-dlp, Whisper)");
    cmd.Options.Add(verifyOpt);
    cmd.Options.Add(clearCacheOpt);
    cmd.Options.Add(redownloadOpt);

    cmd.SetAction(async (parseResult, ct) =>
    {
        var verify = parseResult.GetValue(verifyOpt);
        var clearCache = parseResult.GetValue(clearCacheOpt);
        var redownload = parseResult.GetValue(redownloadOpt);

        Console.WriteLine("=== ConsoleImage Tool Status ===");
        Console.WriteLine($"Platform: {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
        Console.WriteLine($"App Dir:  {AppContext.BaseDirectory}");
        Console.WriteLine();

        // --- Clear caches if requested ---
        if (clearCache || redownload)
        {
            Console.WriteLine("Clearing caches...");

            Console.Write("  FFmpeg: ");
            try { ConsoleImage.Video.Core.FFmpegProvider.ClearCache(); Console.WriteLine("cleared"); }
            catch (Exception ex) { Console.WriteLine($"error: {ex.Message}"); }

            Console.Write("  yt-dlp: ");
            try { ConsoleImage.Core.YtdlpProvider.ClearCache(); Console.WriteLine("cleared"); }
            catch (Exception ex) { Console.WriteLine($"error: {ex.Message}"); }

            Console.Write("  Whisper: ");
            try
            {
                var whisperDir = ConsoleImage.Transcription.WhisperModelDownloader.CacheDirectory;
                if (Directory.Exists(whisperDir))
                {
                    foreach (var file in Directory.EnumerateFiles(whisperDir, "ggml-*.bin"))
                        File.Delete(file);
                    var runtimes = WhisperRuntimeDownloader.RuntimesDirectory;
                    if (Directory.Exists(runtimes)) Directory.Delete(runtimes, true);
                    Console.WriteLine("cleared");
                }
                else
                {
                    Console.WriteLine("(no cache)");
                }
            }
            catch (Exception ex) { Console.WriteLine($"error: {ex.Message}"); }

            Console.WriteLine();

            if (!redownload)
                return 0;
        }

        // --- FFmpeg ---
        Console.WriteLine("[FFmpeg]");
        Console.WriteLine($"  Cache: {ConsoleImage.Video.Core.FFmpegProvider.CacheDirectory}");
        var ffmpegStatus = ConsoleImage.Video.Core.FFmpegProvider.GetDownloadStatus();
        if (ffmpegStatus.NeedsDownload)
        {
            Console.WriteLine($"  Status: NOT FOUND");
            Console.WriteLine($"  URL: {ffmpegStatus.DownloadUrl}");
            if (redownload)
            {
                Console.Write("  Downloading... ");
                try
                {
                    var progress = new Progress<(string Status, double Progress)>(p =>
                    {
                        if (p.Progress > 0) Console.Write($"\r  Downloading... {p.Progress:P0}  ");
                    });
                    var path = await ConsoleImage.Video.Core.FFmpegProvider.GetFFmpegPathAsync(null, progress, ct);
                    Console.WriteLine($"\r  Downloaded: {path}                    ");
                }
                catch (Exception ex) { Console.WriteLine($"FAILED: {ex.Message}"); }
            }
        }
        else
        {
            Console.WriteLine($"  Status: {ffmpegStatus.StatusMessage}");
        }
        Console.WriteLine();

        // --- yt-dlp ---
        Console.WriteLine("[yt-dlp]");
        Console.WriteLine($"  Cache: {ConsoleImage.Core.YtdlpProvider.CacheDirectory}");
        var ytdlpStatus = ConsoleImage.Core.YtdlpProvider.GetDownloadStatus();
        if (ytdlpStatus.NeedsDownload)
        {
            Console.WriteLine($"  Status: NOT FOUND");
            Console.WriteLine($"  URL: {ytdlpStatus.DownloadUrl}");
            if (redownload)
            {
                Console.Write("  Downloading... ");
                try
                {
                    var progress = new Progress<(string Status, double Progress)>(p =>
                    {
                        if (p.Progress > 0) Console.Write($"\r  Downloading... {p.Progress:P0}  ");
                    });
                    var path = await ConsoleImage.Core.YtdlpProvider.GetYtdlpPathAsync(null, progress, ct);
                    Console.WriteLine($"\r  Downloaded: {path}                    ");
                }
                catch (Exception ex) { Console.WriteLine($"FAILED: {ex.Message}"); }
            }
        }
        else
        {
            Console.WriteLine($"  Status: {ytdlpStatus.StatusMessage}");
        }
        Console.WriteLine();

        // --- Whisper Runtime ---
        Console.WriteLine("[Whisper Runtime]");
        Console.WriteLine($"  Cache: {ConsoleImage.Transcription.WhisperRuntimeDownloader.RuntimesDirectory}");
        var runtimeAvailable = ConsoleImage.Transcription.WhisperRuntimeDownloader.IsRuntimeAvailable();
        if (!runtimeAvailable)
        {
            var (rid, sizeMB) = ConsoleImage.Transcription.WhisperRuntimeDownloader.GetRuntimeInfo();
            Console.WriteLine($"  Status: NOT FOUND (need {rid}, ~{sizeMB}MB)");
            if (redownload)
            {
                Console.Write("  Downloading... ");
                try
                {
                    var progress = new Progress<(long downloaded, long total, string status)>(p =>
                    {
                        if (p.total > 0) Console.Write($"\r  Downloading... {p.downloaded * 100 / p.total}%  ");
                        else Console.Write($"\r  {p.status}  ");
                    });
                    var ok = await ConsoleImage.Transcription.WhisperRuntimeDownloader.EnsureRuntimeAsync(progress, ct);
                    Console.WriteLine(ok
                        ? $"\r  Downloaded: {ConsoleImage.Transcription.WhisperRuntimeDownloader.GetAvailableRuntimePath()}                    "
                        : "\r  FAILED to download runtime                    ");
                }
                catch (Exception ex) { Console.WriteLine($"FAILED: {ex.Message}"); }
            }
        }
        else
        {
            var runtimePath = ConsoleImage.Transcription.WhisperRuntimeDownloader.GetAvailableRuntimePath();
            Console.WriteLine($"  Status: OK");
            Console.WriteLine($"  Path: {runtimePath}");

            var canLoad = ConsoleImage.Transcription.WhisperRuntimeDownloader.CanLoadRuntime(out var loadError);
            Console.WriteLine(canLoad
                ? $"  Load test: PASS"
                : $"  Load test: FAIL - {loadError}");
        }
        Console.WriteLine();

        // --- Whisper Model ---
        Console.WriteLine("[Whisper Model]");
        Console.WriteLine($"  Cache: {ConsoleImage.Transcription.WhisperModelDownloader.CacheDirectory}");
        // CA1861 suppressed: static fields aren't available inside the tools
        // command lambda; the array is tiny and created once per invocation.
#pragma warning disable CA1861
        foreach (var size in new[] { "tiny", "base", "small", "medium", "large", "turbo" })
        {
            var cached = ConsoleImage.Transcription.WhisperModelDownloader.IsModelCached(size, "en");
            var (fileName, sizeMB) = ConsoleImage.Transcription.WhisperModelDownloader.GetModelInfo(size, "en");
            if (cached)
                Console.WriteLine($"  {size,-8}: CACHED ({fileName})");
            else
                Console.WriteLine($"  {size,-8}: not downloaded (~{sizeMB}MB)");
        }
#pragma warning restore CA1861

        if (redownload)
        {
            Console.Write("  Downloading base model... ");
            try
            {
                var progress = new Progress<(long downloaded, long total, string status)>(p =>
                {
                    if (p.total > 0) Console.Write($"\r  Downloading base model... {p.downloaded * 100 / p.total}%  ");
                });
                var modelPath = await ConsoleImage.Transcription.WhisperModelDownloader.EnsureModelAsync("base", "en", progress, ct);
                Console.WriteLine($"\r  Downloaded: {modelPath}                    ");
            }
            catch (Exception ex) { Console.WriteLine($"FAILED: {ex.Message}"); }
        }
        Console.WriteLine();

        // --- Verify download URLs ---
        if (verify)
        {
            Console.WriteLine("=== URL Verification ===");
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            httpClient.DefaultRequestHeaders.Add("User-Agent", "ConsoleImage/1.0");

            // Always verify URLs regardless of local install status
            var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
            var ffmpegUrl = rid switch
            {
                "win-x64" or "win-arm64" => "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
                "linux-x64" => "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-linux64-gpl.tar.xz",
                "linux-arm64" => "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-linuxarm64-gpl.tar.xz",
                _ when rid.StartsWith("osx") => "https://evermeet.cx/ffmpeg/getrelease/zip",
                _ => null
            };
            var ytdlpUrl = rid switch
            {
                "win-x64" or "win-arm64" => "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe",
                "linux-x64" => "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux",
                "linux-arm64" => "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_linux_aarch64",
                _ when rid.StartsWith("osx") => "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp_macos",
                _ => null
            };

            var urls = new (string name, string? url)[]
            {
                ("FFmpeg", ffmpegUrl),
                ("yt-dlp", ytdlpUrl),
                ("Whisper Runtime",
                    WhisperRuntimeDownloader.DownloadUrl),
                ("Whisper Model (base)",
                    "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin")
            };

            foreach (var (name, url) in urls)
            {
                if (string.IsNullOrEmpty(url))
                {
                    Console.WriteLine($"  {name,-20}: N/A (unsupported platform)");
                    continue;
                }

                Console.Write($"  {name,-20}: ");
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, url);
                    var response = await httpClient.SendAsync(request, ct);
                    if (response.IsSuccessStatusCode)
                    {
                        var size = response.Content.Headers.ContentLength;
                        Console.WriteLine(size.HasValue ? $"OK ({size.Value / 1024 / 1024}MB)" : "OK");
                    }
                    else
                    {
                        Console.WriteLine($"HTTP {(int)response.StatusCode}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"FAIL: {ex.Message}");
                }
            }
        }

        // --- Cross-platform notes ---
        Console.WriteLine("=== Cross-Platform Notes ===");
        Console.WriteLine("  FFmpeg:  Auto-downloads on first use. ~100MB.");
        Console.WriteLine("           Win/Linux: GitHub builds. macOS: evermeet.cx");
        Console.WriteLine("           Gotcha: ARM64 Windows uses x64 build (emulation)");
        Console.WriteLine("  yt-dlp:  Auto-downloads on first use. ~10MB.");
        Console.WriteLine("           Required only for YouTube URLs.");
        Console.WriteLine("  Whisper: The runtime and selected model download on first use.");
        Console.WriteLine("           Keep the runtimes folder beside the executable for offline use with cached models.");
        Console.WriteLine("           Gotcha: macOS uses 'macos' RID, not 'osx' in NuGet packages");

        return 0;
    });

    return cmd;
}

// === Plex subcommand ===

static Command CreatePlexSubcommand()
{
    var queryArg     = new Argument<string?>("query") { Description = "Search query (omit to browse libraries)", Arity = ArgumentArity.ZeroOrOne };
    var loginOpt     = new Option<bool>("--login")      { Description = "Save Plex server URL and token" };
    var playOpt      = new Option<string?>("--play")    { Description = "Play item by Plex rating key" };
    var brailleOpt   = new Option<bool>("--braille", "-B") { Description = "Braille render mode (default)" };
    var blocksOpt    = new Option<bool>("--blocks", "-b")  { Description = "Color blocks render mode" };
    var widthOpt     = new Option<int?>("--width", "-w")   { Description = "Max render width in characters" };
    var yesOpt       = new Option<bool>("--yes", "-y")     { Description = "Auto-confirm downloads" };

    var cmd = new Command("plex", "Browse and play media from a Plex Media Server");
    cmd.Arguments.Add(queryArg);
    cmd.Options.Add(loginOpt);
    cmd.Options.Add(playOpt);
    cmd.Options.Add(brailleOpt);
    cmd.Options.Add(blocksOpt);
    cmd.Options.Add(widthOpt);
    cmd.Options.Add(yesOpt);

    cmd.SetAction(async (parseResult, ct) =>
    {
        var query       = parseResult.GetValue(queryArg);
        var doLogin     = parseResult.GetValue(loginOpt);
        var directPlay  = parseResult.GetValue(playOpt);
        var useBraille  = parseResult.GetValue(brailleOpt);
        var useBlocks   = parseResult.GetValue(blocksOpt);
        var width       = parseResult.GetValue(widthOpt);
        var autoConfirm = parseResult.GetValue(yesOpt);

        var maxWidth  = width ?? (Console.WindowWidth  > 4 ? Console.WindowWidth  - 2 : 120);
        var maxHeight =           Console.WindowHeight > 4 ? Console.WindowHeight - 4 : 40;

        return await PlexHandler.HandleAsync(
            query, directPlay, doLogin,
            useBraille, useBlocks,
            maxWidth, maxHeight,
            ffmpegPath: null,
            noAutoDownload: false,
            autoConfirm: autoConfirm,
            ct);
    });

    return cmd;
}

Command CreateConfigSubcommand()
{
    var initOpt = new Option<bool>("--init") { Description = "Create a defaults.json config file with all options documented" };
    var pathOpt = new Option<bool>("--path") { Description = "Show the config file path" };
    var showOpt = new Option<bool>("--show") { Description = "Show current config values" };

    var cmd = new Command("config", "Manage default settings (render mode, size, gamma, etc.)");
    cmd.Options.Add(initOpt);
    cmd.Options.Add(pathOpt);
    cmd.Options.Add(showOpt);

    cmd.SetAction((parseResult, _) =>
    {
        var init = parseResult.GetValue(initOpt);
        var showPath = parseResult.GetValue(pathOpt);
        var show = parseResult.GetValue(showOpt);

        var userPath = TemplateHelper.GetUserDefaultsPath();
        var portablePath = Path.Combine(AppContext.BaseDirectory, "defaults.json");

        if (showPath || (!init && !show))
        {
            Console.WriteLine("Config file locations (first found wins):");
            Console.WriteLine($"  1. {portablePath} {(File.Exists(portablePath) ? "[EXISTS]" : "")}");
            Console.WriteLine($"  2. {userPath} {(File.Exists(userPath) ? "[EXISTS]" : "")}");
            Console.WriteLine();

            var loaded = TemplateHelper.LoadUserDefaults();
            if (loaded != null)
                Console.WriteLine("Active config: loaded");
            else
                Console.WriteLine("No config loaded (using built-in defaults)");

            Console.WriteLine();
            Console.WriteLine("Run 'consoleimage config --init' to create a config file.");
            Console.WriteLine("Run 'consoleimage config --show' to see current values.");
        }

        if (init)
        {
            if (File.Exists(userPath))
            {
                Console.WriteLine($"Config already exists: {userPath}");
                Console.WriteLine("Edit it directly or delete it to re-create.");
            }
            else
            {
                TemplateHelper.CreateDefaultsFile(userPath);
                Console.WriteLine($"Created config file: {userPath}");
                Console.WriteLine("Edit it to set your preferred defaults.");
                Console.WriteLine("Only set values you want to change — null/omitted values use built-in defaults.");
            }
        }

        if (show)
        {
            var loaded = TemplateHelper.LoadUserDefaults();
            if (loaded == null)
            {
                Console.WriteLine("No config file found. Using built-in defaults.");
                Console.WriteLine();
                Console.WriteLine("Built-in defaults:");
                Console.WriteLine("  Render mode: braille");
                Console.WriteLine("  Max size:    terminal dimensions");
                Console.WriteLine("  Contrast:    2.5");
                Console.WriteLine("  Gamma:       0.65 (1.0 for dual)");
                Console.WriteLine("  Color:       enabled (24-bit)");
                Console.WriteLine("  Speed:       1.0x");
                Console.WriteLine("  Loop:        infinite");
            }
            else
            {
                Console.WriteLine("Active config values (null = built-in default):");
                // Show non-null values
                if (loaded.MaxWidth.HasValue) Console.WriteLine($"  MaxWidth:     {loaded.MaxWidth}");
                if (loaded.MaxHeight.HasValue) Console.WriteLine($"  MaxHeight:    {loaded.MaxHeight}");
                if (loaded.Width.HasValue) Console.WriteLine($"  Width:        {loaded.Width}");
                if (loaded.Height.HasValue) Console.WriteLine($"  Height:       {loaded.Height}");
                if (loaded.Ascii == true) Console.WriteLine("  Mode:         ascii");
                else if (loaded.Blocks == true) Console.WriteLine("  Mode:         blocks");
                else if (loaded.Matrix == true) Console.WriteLine("  Mode:         matrix");
                else if (loaded.Monochrome == true) Console.WriteLine("  Mode:         monochrome");
                else if (loaded.Braille == true) Console.WriteLine("  Mode:         braille");
                if (loaded.Contrast.HasValue) Console.WriteLine($"  Contrast:     {loaded.Contrast}");
                if (loaded.Gamma.HasValue) Console.WriteLine($"  Gamma:        {loaded.Gamma}");
                if (loaded.CharAspect.HasValue) Console.WriteLine($"  CharAspect:   {loaded.CharAspect}");
                if (loaded.NoColor == true) Console.WriteLine("  Color:        disabled");
                if (loaded.Speed.HasValue) Console.WriteLine($"  Speed:        {loaded.Speed}x");
                if (loaded.Loop.HasValue) Console.WriteLine($"  Loop:         {loaded.Loop}");
                if (loaded.Fps.HasValue) Console.WriteLine($"  FPS:          {loaded.Fps}");
                if (loaded.WhisperModel != null) Console.WriteLine($"  WhisperModel: {loaded.WhisperModel}");
                if (loaded.Subs != null) Console.WriteLine($"  Subs:         {loaded.Subs}");
                if (loaded.ShowStatus == true) Console.WriteLine("  Status:       shown");
            }
        }

        return Task.FromResult(0);
    });

    return cmd;
}