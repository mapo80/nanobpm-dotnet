using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace NanoBpm.DotNet.Internal;

/// <summary>
/// Locates the <c>nanobpm_worker</c> executable. Search order:
/// <list type="number">
/// <item><see cref="BpmEngineOptions.WorkerPath"/></item>
/// <item>the <c>NANOBPM_WORKER_PATH</c> environment variable</item>
/// <item><c>AppContext.BaseDirectory/nanobpm_worker</c> (RID-specific build/publish)</item>
/// <item><c>AppContext.BaseDirectory/runtimes/&lt;rid&gt;/native/nanobpm_worker</c> (NuGet layout, portable app)</item>
/// <item><c>output/&lt;rid&gt;/bin/nanobpm_worker</c> in AppContext.BaseDirectory or one of its parents (development checkout)</item>
/// </list>
/// An explicit path (option or environment variable) that does not exist is an error rather than
/// a reason to keep searching, so a misconfiguration is never silently ignored.
/// </summary>
internal static class WorkerLocator
{
    public const string EnvironmentVariable = "NANOBPM_WORKER_PATH";

    private const int MaxParentLevels = 10;

    public static string ExecutableName => GetExecutableName(RuntimeInformation.IsOSPlatform(OSPlatform.Windows));

    internal static string GetExecutableName(bool windows) => windows ? "nanobpm_worker.exe" : "nanobpm_worker";

    /// <summary>Find the worker, make sure it is executable, and return its full path.</summary>
    /// <exception cref="BpmEngineException">No worker found (<see cref="BpmEngineErrorCode.WorkerNotFound"/>).</exception>
    public static string FindWorkerExecutable(string? explicitPath = null) =>
        FindWorkerExecutable(explicitPath, Environment.GetEnvironmentVariable(EnvironmentVariable), AppContext.BaseDirectory, GetPortableRuntimeIdentifier());

    internal static string FindWorkerExecutable(string? explicitPath, string? environmentPath, string baseDirectory, string rid)
    {
        if (!string.IsNullOrEmpty(explicitPath))
            return Accept(explicitPath!, $"{nameof(BpmEngineOptions)}.{nameof(BpmEngineOptions.WorkerPath)}");

        if (!string.IsNullOrEmpty(environmentPath))
            return Accept(environmentPath!, $"the {EnvironmentVariable} environment variable");

        var searched = new List<string>();
        foreach (var candidate in GetCandidates(baseDirectory, rid))
        {
            searched.Add(candidate);
            if (File.Exists(candidate))
                return Prepare(Path.GetFullPath(candidate));
        }

        throw new BpmEngineException(
            $"Cannot find the {ExecutableName} executable. Install the NanoBpm.DotNet.NativeAssets package " +
            $"for this platform ({rid}), set {nameof(BpmEngineOptions)}.{nameof(BpmEngineOptions.WorkerPath)}, " +
            $"or set the {EnvironmentVariable} environment variable. Searched: {string.Join(", ", searched)}",
            BpmEngineErrorCode.WorkerNotFound);
    }

    /// <summary>The automatic search locations, in order.</summary>
    internal static IEnumerable<string> GetCandidates(string baseDirectory, string rid)
    {
        var name = ExecutableName;
        yield return Path.Combine(baseDirectory, name);
        yield return Path.Combine(baseDirectory, "runtimes", rid, "native", name);

        // Development fallback: a checkout where the native build wrote output/<rid>/bin/.
        var dir = new DirectoryInfo(baseDirectory);
        for (int i = 0; i < MaxParentLevels && dir != null; i++, dir = dir.Parent)
            yield return Path.Combine(dir.FullName, "output", rid, "bin", name);
    }

    private static string Accept(string path, string source)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new BpmEngineException(
                $"The {ExecutableName} executable configured by {source} does not exist: {full}",
                BpmEngineErrorCode.WorkerNotFound);
        return Prepare(full);
    }

    /// <summary>
    /// Portable runtime identifier of the current process: linux-x64, linux-arm64,
    /// linux-musl-x64, osx-arm64, osx-x64, win-x64, win-arm64, … (NuGet <c>runtimes/</c> names).
    /// </summary>
    public static string GetPortableRuntimeIdentifier()
    {
        string os;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            os = "win";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            os = "osx";
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            os = IsMusl() ? "linux-musl" : "linux";
        else
            os = "unix";
        return BuildRuntimeIdentifier(os, RuntimeInformation.ProcessArchitecture);
    }

    internal static string BuildRuntimeIdentifier(string os, Architecture architecture)
    {
        string arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            var other => other.ToString().ToLowerInvariant()
        };
        return $"{os}-{arch}";
    }

    /// <summary>True on a musl-based Linux (Alpine…): its dynamic loader is /lib/ld-musl-*.</summary>
    internal static bool IsMusl(string libDirectory = "/lib")
    {
        try
        {
            return Directory.Exists(libDirectory) && Directory.EnumerateFiles(libDirectory, "ld-musl-*").Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// On Unix, make sure the worker has its execute bits: NuGet does not preserve file modes
    /// when it extracts packages (the NativeAssets .targets fix the copy in the build output;
    /// this covers the cases they can't, e.g. running from the package cache).
    /// </summary>
    internal static string Prepare(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            EnsureExecutable(path);
        return path;
    }

    internal static void EnsureExecutable(string path)
    {
        try
        {
#if NET7_0_OR_GREATER
            if (OperatingSystem.IsWindows())
                return;
            const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(path, mode | Execute);
#else
            // netstandard2.0 has no API to read the file mode: ask chmod (a no-op when the bits
            // are already set). Done once per worker start.
            using var chmod = Process.Start(new ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = "a+x \"" + path.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            });
            chmod?.WaitForExit(5000);
#endif
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Read-only file system or not the owner: starting the worker will report the problem.
        }
    }
}
