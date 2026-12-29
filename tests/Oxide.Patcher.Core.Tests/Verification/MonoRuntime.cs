using System.Diagnostics;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The Mono runtime named by <c>OXIDE_TEST_MONO</c>, one of:
/// <list type="bullet">
/// <item>a Mono executable (<c>mono</c> or <c>mono.exe</c>), or a folder holding one directly or in <c>bin</c>: the program is run with it, and
/// compiled against <c>lib/mono/4.5/mscorlib.dll</c> of that installation (or else the <c>mscorlib.dll</c> of <c>OXIDE_TEST_RUST_MANAGED</c>);</item>
/// <item>the <c>MonoBleedingEdge</c> folder of a Unity game (an embedding-only runtime, <c>EmbedRuntime/mono-2.0-bdwgc.dll</c>, as the Rust
/// server ships it): the program is run by a small .NET host that loads that runtime the way the Unity player does, with the game's
/// <c>*_Data/Managed</c> folder (next to <c>MonoBleedingEdge</c>) as its class libraries, and compiled against that folder's <c>mscorlib.dll</c>.</item>
/// </list>
/// A test that needs Mono is skipped when the variable is unset, and skipped with the reason when it names neither.
/// </summary>
internal sealed class MonoRuntime
{
    private const string _variable = "OXIDE_TEST_MONO";
    private const string _embedLibrary = "mono-2.0-bdwgc.dll";

    /// <summary>
    /// The host for an embedding-only runtime: loads it, points it at the class libraries and runs the program's entry point.
    /// </summary>
    private const string _hostSource = """
        using System;
        using System.Runtime.InteropServices;
        public static unsafe class Host
        {
            // args: runtime library, class library folder, config folder, program
            public static int Main(string[] args)
            {
                var runtime = NativeLibrary.Load(args[0]);
                var setDirs = (delegate* unmanaged<IntPtr, IntPtr, void>)NativeLibrary.GetExport(runtime, "mono_set_dirs");
                var setAssembliesPath = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(runtime, "mono_set_assemblies_path");
                var init = (delegate* unmanaged<IntPtr, IntPtr, IntPtr>)NativeLibrary.GetExport(runtime, "mono_jit_init_version");
                var open = (delegate* unmanaged<IntPtr, IntPtr, IntPtr>)NativeLibrary.GetExport(runtime, "mono_domain_assembly_open");
                var exec = (delegate* unmanaged<IntPtr, IntPtr, int, IntPtr*, int>)NativeLibrary.GetExport(runtime, "mono_jit_exec");
                var program = Marshal.StringToCoTaskMemUTF8(args[3]);
                setDirs(Marshal.StringToCoTaskMemUTF8(args[1]), Marshal.StringToCoTaskMemUTF8(args[2]));
                setAssembliesPath(Marshal.StringToCoTaskMemUTF8(args[1] + ";" + System.IO.Path.GetDirectoryName(args[3])));
                var domain = init(Marshal.StringToCoTaskMemUTF8("oxide-test"), Marshal.StringToCoTaskMemUTF8("v4.0.30319"));
                if (domain == IntPtr.Zero) { Console.Error.WriteLine("mono_jit_init_version failed"); return 90; }
                var assembly = open(domain, program);
                if (assembly == IntPtr.Zero) { Console.Error.WriteLine("mono_domain_assembly_open failed"); return 91; }
                var argv = stackalloc IntPtr[1];
                argv[0] = program;
                var code = exec(domain, assembly, 1, argv);
                Console.Out.Flush();
                return code;
            }
        }
        """;

    /// <summary>
    /// How long a program may run before it is killed and the test fails.
    /// </summary>
    private static readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(60);

    private readonly string? _executable;
    private readonly (string Library, string ClassLibraries, string Config)? _embedded;
    private readonly TimeSpan _timeout;

    private MonoRuntime(string? executable, (string, string, string)? embedded, string mscorlib, TimeSpan timeout)
    {
        _executable = executable;
        _embedded = embedded;
        Mscorlib = mscorlib;
        _timeout = timeout;
    }

    /// <summary>
    /// The <c>mscorlib.dll</c> programs for this runtime are compiled against.
    /// </summary>
    public string Mscorlib { get; }

    /// <summary>
    /// The runtime of <c>OXIDE_TEST_MONO</c>; skips the calling test when the variable is unset.
    /// </summary>
    public static MonoRuntime FromEnvironment()
    {
        var value = Environment.GetEnvironmentVariable(_variable);
        Assert.SkipWhen(string.IsNullOrEmpty(value), _variable + " is not set");

        return From(value);
    }

    /// <summary>
    /// The runtime a set <c>OXIDE_TEST_MONO</c> names; fails the calling test when it names no usable Mono (a set variable never skips).
    /// </summary>
    internal static MonoRuntime From(string value)
    {
        if (FindExecutable(value) is { } executable)
        {
            var mscorlib = FindMscorlib(executable)
                ?? Unusable($"{_variable} is '{value}': no mscorlib.dll for the Mono at '{executable}': neither lib/mono/4.5 of its installation nor OXIDE_TEST_RUST_MANAGED has one");

            return new MonoRuntime(executable, null, mscorlib, _defaultTimeout);
        }

        var library = Path.Combine(value, "EmbedRuntime", _embedLibrary);
        if (!File.Exists(library))
        {
            Unusable($"{_variable} is '{value}', which is neither a Mono executable, a folder with one (mono, mono.exe, bin/...), nor a Unity MonoBleedingEdge folder (EmbedRuntime/{_embedLibrary})");
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(value))!;
        var managed = (Directory.Exists(parent) ? Directory.EnumerateDirectories(parent, "*_Data") : [])
            .Select(data => Path.Combine(data, "Managed"))
            .FirstOrDefault(folder => File.Exists(Path.Combine(folder, "mscorlib.dll")))
            ?? Unusable($"{_variable} is '{value}': no *_Data/Managed/mscorlib.dll next to it to serve as the class libraries of the embedded runtime");

        return new MonoRuntime(null, (library, managed, Path.Combine(value, "etc")), Path.Combine(managed, "mscorlib.dll"), _defaultTimeout);
    }

    /// <summary>
    /// A runtime that runs programs with <paramref name="executable"/> (tests of the helper itself).
    /// </summary>
    internal static MonoRuntime ForExecutable(string executable, TimeSpan timeout) => new(executable, null, string.Empty, timeout);

    /// <summary>
    /// Writes the <c>runtimeconfig.json</c> that lets <c>dotnet</c> run <paramref name="name"/><c>.dll</c> on the running major version.
    /// </summary>
    internal static void WriteRuntimeConfig(string folder, string name) =>
        File.WriteAllText(Path.Combine(folder, name + ".runtimeconfig.json"),
            $$"""{ "runtimeOptions": { "tfm": "net{{Environment.Version.Major}}.0", "framework": { "name": "Microsoft.NETCore.App", "version": "{{Environment.Version.Major}}.0.0" } } }""");

    /// <summary>
    /// Runs a program with Mono and returns its exit code, its output lines and its error output. A program still running after the timeout
    /// (or when <paramref name="ct"/> is cancelled) is killed with its whole process tree and the test fails with the output so far.
    /// </summary>
    public async Task<(int ExitCode, string[] Output, string Errors)> RunAsync(string program, CancellationToken ct)
    {
        ProcessStartInfo start;
        if (_executable is not null)
        {
            start = new ProcessStartInfo(_executable);
            start.ArgumentList.Add(program);
        }
        else
        {
            var (library, classLibraries, config) = _embedded!.Value;
            var folder = Path.GetDirectoryName(program)!;
            var host = Path.Combine(folder, "MonoHost.dll");
            File.WriteAllBytes(host, CorpusCompiler.CompileProgram(_hostSource, "MonoHost"));
            WriteRuntimeConfig(folder, "MonoHost");
            start = new ProcessStartInfo("dotnet");
            foreach (var argument in new[] { host, library, classLibraries, config, program })
            {
                start.ArgumentList.Add(argument);
            }
        }

        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.WorkingDirectory = Path.GetDirectoryName(program)!;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Mono did not start.");
        var lines = new List<string>();
        var errors = new System.Text.StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line)
            {
                lock (lines)
                {
                    lines.Add(line.TrimStart('\uFEFF').TrimEnd('\r')); // Mono writes a byte order mark before its first line
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { } line)
            {
                lock (errors)
                {
                    errors.AppendLine(line);
                }
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await process.WaitForExitAsync(CancellationToken.None); // flushes the output events
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            string[] soFar;
            lock (lines)
            {
                soFar = [.. lines.Where(l => l.Length > 0)];
            }

            Assert.Fail($"The program did not finish within {_timeout.TotalSeconds:F0} s and was killed; output so far: |{string.Join("|", soFar)}|; errors: {errors}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        lock (lines)
        {
            return (process.ExitCode, [.. lines.Where(l => l.Length > 0)], errors.ToString());
        }
    }

    /// <summary>
    /// A set variable that names no usable Mono fails the test (it never skips).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static string Unusable(string message)
    {
        Assert.Fail(message);

        return message;
    }

    private static string? FindExecutable(string value)
    {
        if (File.Exists(value))
        {
            return value;
        }

        if (!Directory.Exists(value))
        {
            return null;
        }

        string[] candidates = ["mono.exe", "mono", Path.Combine("bin", "mono.exe"), Path.Combine("bin", "mono")];

        return candidates.Select(c => Path.Combine(value, c)).FirstOrDefault(File.Exists);
    }

    private static string? FindMscorlib(string executable)
    {
        var bin = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var root = string.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(bin)! : bin;
        var installed = Path.Combine(root, "lib", "mono", "4.5", "mscorlib.dll");
        if (File.Exists(installed))
        {
            return installed;
        }

        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var game = string.IsNullOrEmpty(managed) ? null : Path.Combine(managed, "mscorlib.dll");

        return game is not null && File.Exists(game) ? game : null;
    }
}
