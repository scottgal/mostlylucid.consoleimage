using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using Whisper.net.LibraryLoader;

namespace ConsoleImage.Transcription;

/// <summary>Resolve the Whisper CPU runtime without modifying the application directory.</summary>
public static class WhisperRuntimeDownloader
{
    // Pin the downloaded native code to the same NuGet packages used by the release build.
    private const string Version = "1.9.6";
    private const string CpuHash = "VYY40yrPOjFja0Sd17xX4uxO2CWwvOF1GSk2oQNSu3MeH6Z1N4AdxA11GSknRxqddUEduH6FjxvaAq7nnVmV9Q==";
    private const string NoAvxHash = "21Mv6xbE0/wiFYwWYsVkdYSDNHntJCC0c5QU7irmsWjCPmZy0tbRHPnY8WfaSJ1Vm2qhhL0hsjqgNWPprbUJnA==";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _selectedRoot;

    public static string CacheDirectory => WhisperModelDownloader.CacheDirectory;
    private static string CacheRoot => Path.Combine(CacheDirectory, Version);
    public static string RuntimesDirectory => Path.Combine(CacheRoot, "runtimes");
    public static string? LastError { get; private set; }

    public static bool IsAvxSupported() => Avx.IsSupported;

    // Whisper.net's standard x86 build requires all four features, including F16C (CPUID ECX bit 29).
    public static bool NeedsNoAvxVariant() =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.X86 &&
        !(Avx.IsSupported && Avx2.IsSupported && Fma.IsSupported &&
          (X86Base.CpuId(1, 0).Ecx & (1 << 29)) != 0);

    public static string GetRuntimeIdentifier()
    {
        var platform = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return $"{platform}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
    }

    private static string PackageRid => GetRuntimeIdentifier().Replace("osx-", "macos-");
    private static string Package => NeedsNoAvxVariant() ? "whisper.net.runtime.noavx" : "whisper.net.runtime";
    public static string DownloadUrl => $"https://api.nuget.org/v3-flatcontainer/{Package}/{Version}/{Package}.{Version}.nupkg";
    private static string RelativeDirectory => NeedsNoAvxVariant()
        ? Path.Combine("runtimes", "noavx", PackageRid)
        : Path.Combine("runtimes", PackageRid);

    private static string Library(string name) => OperatingSystem.IsWindows() ? name + ".dll"
        : "lib" + name + (OperatingSystem.IsMacOS() ? ".dylib" : ".so");

    public static string GetNativeLibraryName() => Library("whisper");
    public static (string rid, int sizeMB) GetRuntimeInfo() => (GetRuntimeIdentifier(), NeedsNoAvxVariant() ? 3 : 21);

    private static IEnumerable<string> Libraries()
    {
        // Dependency order matters for @rpath on macOS and DLL resolution on Windows.
        yield return Library("ggml-base-whisper");
        yield return Library("ggml-cpu-whisper");
        if (OperatingSystem.IsMacOS())
        {
            yield return Library("ggml-blas-whisper");
            yield return Library("ggml-metal-whisper");
        }
        yield return Library("ggml-whisper");
        yield return GetNativeLibraryName();
    }

    private static IEnumerable<string> Roots()
    {
        yield return AppContext.BaseDirectory;
        yield return CacheRoot;
    }

    private static string NativePath(string root) => Path.Combine(root, RelativeDirectory, GetNativeLibraryName());
    public static IEnumerable<string> GetSearchPaths() => Roots().Select(NativePath);
    public static bool IsRuntimeAvailable() => GetAvailableRuntimePath() != null;
    public static string? GetAvailableRuntimePath() => _selectedRoot != null
        ? NativePath(_selectedRoot) : GetSearchPaths().FirstOrDefault(File.Exists);

    private static bool Probe(string root, out string? error)
    {
        var handles = new Stack<IntPtr>();
        try
        {
            foreach (var file in Libraries())
                handles.Push(NativeLibrary.Load(Path.Combine(root, RelativeDirectory, file)));
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            while (handles.TryPop(out var handle)) NativeLibrary.Free(handle);
        }
    }

    public static bool CanLoadRuntime(out string? errorMessage)
    {
        errorMessage = "Whisper native library not found.";
        foreach (var root in Roots())
        {
            if (!File.Exists(NativePath(root)) || !Probe(root, out errorMessage)) continue;
            _selectedRoot = root;
            return true;
        }
        return false;
    }

    public static void ConfigureRuntimePath()
    {
        var root = _selectedRoot ?? Roots().FirstOrDefault(r => File.Exists(NativePath(r)));
        if (root == null) return;
        // Whisper.net appends runtimes/[noavx/]platform-arch to the parent of LibraryPath.
        RuntimeOptions.LibraryPath = Path.Combine(root, GetNativeLibraryName());
        if (NeedsNoAvxVariant()) RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.CpuNoAvx];
    }

    public static async Task<bool> EnsureRuntimeAsync(
        IProgress<(long downloaded, long total, string status)>? progress = null,
        CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            LastError = null;
            if (_selectedRoot == null && !CanLoadRuntime(out var error))
            {
                if (IsRuntimeAvailable()) progress?.Report((0, 0, $"Whisper load failed: {error}"));
                progress?.Report((0, 0, $"Downloading {Package} {Version} for {PackageRid}..."));
                await InstallAsync(progress, ct);
                if (!CanLoadRuntime(out error))
                    throw new InvalidOperationException($"Downloaded Whisper runtime failed to load: {error}");
            }
            ConfigureRuntimePath();
            progress?.Report((0, 0, $"Runtime: {GetAvailableRuntimePath()}"));
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = ex.Message;
            progress?.Report((0, 0, ex.Message));
            return false;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task InstallAsync(IProgress<(long, long, string)>? progress, CancellationToken ct)
    {
        var bytes = await Client.GetByteArrayAsync(DownloadUrl, ct);
        var expected = NeedsNoAvxVariant() ? NoAvxHash : CpuHash;
        if (!SHA512.HashData(bytes).AsSpan().SequenceEqual(Convert.FromBase64String(expected)))
            throw new InvalidDataException($"Invalid {Package} package checksum.");

        using var archive = new ZipArchive(new MemoryStream(bytes));
        var directory = Path.Combine(CacheRoot, RelativeDirectory);
        Directory.CreateDirectory(directory);
        foreach (var file in Libraries())
        {
            ct.ThrowIfCancellationRequested();
            var entry = archive.GetEntry($"build/{PackageRid}/{file}")
                ?? throw new InvalidDataException($"Missing {file} for {PackageRid} in {Package}.");
            var destination = Path.Combine(directory, file);
            var temp = destination + $".{Guid.NewGuid():N}.tmp";
            try
            {
                entry.ExtractToFile(temp);
                File.Move(temp, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        progress?.Report((bytes.Length, bytes.Length, $"Installed {Package} {Version}"));
    }

    public static string? CheckLinuxDependencies()
    {
        if (!OperatingSystem.IsLinux() || GetAvailableRuntimePath() is not { } path) return null;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("ldd")
            {
                ArgumentList = { path }, RedirectStandardOutput = true, UseShellExecute = false
            });
            if (proc == null) return null;
            var output = proc.StandardOutput.ReadToEnd();
            var missing = output.Split('\n').Where(l => l.Contains("not found")).ToArray();
            return missing.Length == 0 ? null : string.Join("\n", missing);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public static string GetManualInstallInstructions(string rid) =>
        $"Extract build/{rid.Replace("osx-", "macos-")}/ from https://www.nuget.org/packages/{Package}/{Version} " +
        $"into {Path.Combine(CacheRoot, RelativeDirectory)} or install the Whisper release archive.";
}
