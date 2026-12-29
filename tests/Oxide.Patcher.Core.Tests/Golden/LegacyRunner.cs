using System.Diagnostics;
using System.Text;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// What one run of the legacy tool returned and printed.
/// </summary>
/// <param name="ExitCode">The process exit code (with <c>-strict</c>: 1 when a patch was skipped or failed).</param>
/// <param name="Output">Everything it wrote to standard output and standard error.</param>
internal sealed record LegacyRun(int ExitCode, string Output);

/// <summary>
/// Runs the frozen legacy tool (<c>OxidePatcher.exe</c>, built by <c>tools/build-legacy.ps1</c>) headless on a project and a folder.
/// </summary>
/// <remarks>
/// The build is taken from <c>OXIDE_TEST_LEGACY_BUILD</c> when set (it must then hold <c>OxidePatcher.exe</c>; a set variable never skips),
/// else from <c>artifacts/legacy</c> of the repository, which is built once per test run when it is missing. The legacy tool loads
/// Oxide.Core from its own folder, writes <c>log.txt</c> there and may save the project file, so every run gets a private copy of the build
/// and of the project in a temporary folder. It rewrites the assemblies of the target folder in place and creates their <c>_Original</c>
/// copies there: callers pass a copy of the real folder, never the real one.
/// </remarks>
internal static class LegacyRunner
{
    /// <summary>
    /// Names the folder of a legacy build to use instead of <c>artifacts/legacy</c>.
    /// </summary>
    public const string BuildVariable = "OXIDE_TEST_LEGACY_BUILD";

    private const string _executable = "OxidePatcher.exe";

    private static readonly TimeSpan _timeout = TimeSpan.FromMinutes(10);

    private static readonly Lazy<string> _build = new(LocateOrBuild);

    /// <summary>
    /// Copies the legacy build to a temporary folder with <paramref name="oxideCorePath"/> as its <c>Oxide.Core.dll</c> and runs
    /// <c>OxidePatcher.exe -c &lt;opj&gt; -p &lt;dir&gt; -strict</c>.
    /// </summary>
    /// <param name="opjPath">The project; a copy is passed to the tool.</param>
    /// <param name="targetDirectory">The folder to patch in place (a copy of the real folder). It must hold <c>Oxide.Core.dll</c> too when the project adds fields.</param>
    /// <param name="oxideCorePath">The Oxide.Core assembly the tool resolves <c>Interface</c> from.</param>
    /// <returns>The exit code: 0 when every patch applied.</returns>
    public static int Run(string opjPath, string targetDirectory, string oxideCorePath) =>
        Execute(opjPath, targetDirectory, oxideCorePath).ExitCode;

    /// <summary>
    /// As <see cref="Run"/>, with extra arguments after the standard ones, returning the output too.
    /// </summary>
    /// <param name="opjPath">The project; a copy is passed to the tool.</param>
    /// <param name="targetDirectory">The folder to patch in place.</param>
    /// <param name="oxideCorePath">The Oxide.Core assembly.</param>
    /// <param name="extraArguments">For example <c>-skip</c> or <c>-docs &lt;file&gt;</c>.</param>
    /// <returns>The exit code and the output.</returns>
    public static LegacyRun Execute(string opjPath, string targetDirectory, string oxideCorePath, params string[] extraArguments)
    {
        var build = Build();
        using var scratch = new TempDirectory();
        var tool = scratch.Combine("tool");
        CopyDirectory(build, tool);
        File.Copy(oxideCorePath, Path.Combine(tool, "Oxide.Core.dll"), overwrite: true);
        var opj = scratch.Combine("project.opj");
        File.Copy(opjPath, opj);

        string[] arguments = ["-c", opj, "-p", Path.GetFullPath(targetDirectory), "-strict", .. extraArguments];
        // The legacy parser matches options by substring (Program.cs: arg.Contains("-skip") and so on), so no path may contain one.
        foreach (var path in arguments.Where(a => !a.StartsWith('-')))
        {
            Assert.False(new[] { "-unflag", "-verify", "-skip" }.Any(o => path.Contains(o, StringComparison.Ordinal)), $"The legacy tool would read the path {path} as an option.");
        }

        var start = new ProcessStartInfo(Path.Combine(tool, _executable))
        {
            WorkingDirectory = scratch.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The legacy tool did not start.");
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(_timeout))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"The legacy tool did not finish within {_timeout.TotalMinutes} minutes. Output:\n{output}");
        }

        process.WaitForExit();
        lock (output)
        {
            return new LegacyRun(process.ExitCode, output.ToString());
        }
    }

    /// <summary>
    /// The folder holding <c>OxidePatcher.exe</c>; skips on other platforms than Windows.
    /// </summary>
    /// <returns>The folder.</returns>
    public static string Build()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly.Reason);

        return _build.Value;
    }

    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.Append(line).Append('\n');
        }
    }

    private static string LocateOrBuild()
    {
        var configured = Environment.GetEnvironmentVariable(BuildVariable);
        if (!string.IsNullOrEmpty(configured))
        {
            return File.Exists(Path.Combine(configured, _executable))
                ? configured
                : throw new InvalidOperationException($"{BuildVariable} is set to {configured}, which holds no {_executable}.");
        }

        var root = RepositoryRoot() ?? throw new InvalidOperationException(
            $"The repository (Oxide.Patcher.slnx with tools/build-legacy.ps1) was not found above {AppContext.BaseDirectory}; set {BuildVariable} to a legacy build.");
        var folder = Path.Combine(root, "artifacts", "legacy");
        if (File.Exists(Path.Combine(folder, _executable)))
        {
            return folder;
        }

        // Built once per test run when missing, as the CI golden job does before the tests.
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root, "tools", "build-legacy.ps1"), "-Output", folder })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("powershell.exe did not start.");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(_timeout))
        {
            // The script starts dotnet build and its node processes: stop them all.
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"tools/build-legacy.ps1 did not finish within {_timeout.TotalMinutes} minutes and was stopped.");
        }

        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(Path.Combine(folder, _executable)))
        {
            throw new InvalidOperationException($"tools/build-legacy.ps1 failed with exit code {process.ExitCode}:\n{stdout.Result}\n{stderr.Result}");
        }

        return folder;
    }

    private static string? RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Oxide.Patcher.slnx")) && File.Exists(Path.Combine(directory.FullName, "tools", "build-legacy.ps1")))
            {
                return directory.FullName;
            }
        }

        return null;
    }

    /// <summary>
    /// Copies every file of a folder and its subfolders.
    /// </summary>
    /// <param name="source">The folder to copy.</param>
    /// <param name="target">The new folder.</param>
    public static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
}
