using System.Diagnostics;
using System.Globalization;
using Oxide.Patcher.Corpus;
using Xunit;
using Xunit.Sdk;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The Mono helper of the execution tests: a set but unusable <c>OXIDE_TEST_MONO</c> fails, and a program that hangs is killed.
/// </summary>
public sealed class MonoRuntimeTests
{
    [Fact]
    public void A_value_that_names_no_Mono_fails_instead_of_skipping()
    {
        using var folder = new TempDirectory();

        var exception = Record.Exception(() => MonoRuntime.From(folder.Combine("no-mono-here")));

        Assert.IsType<FailException>(exception);
        Assert.Contains("no-mono-here", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_MonoBleedingEdge_folder_without_a_Managed_folder_next_to_it_fails()
    {
        using var folder = new TempDirectory();
        Directory.CreateDirectory(folder.Combine("MonoBleedingEdge", "EmbedRuntime"));
        File.WriteAllBytes(folder.Combine("MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll"), [0]);

        var exception = Record.Exception(() => MonoRuntime.From(folder.Combine("MonoBleedingEdge")));

        Assert.IsType<FailException>(exception);
        Assert.Contains("Managed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_program_that_does_not_finish_in_time_is_killed_and_fails_with_its_output()
    {
        // A stand-in "runtime": dotnet running a program that prints its process id and never ends.
        using var folder = new TempDirectory();
        var program = folder.Combine("Hang.dll");
        File.WriteAllBytes(program, CorpusCompiler.CompileProgram(
            "public static class P { public static void Main() { System.Console.WriteLine(System.Environment.ProcessId); System.Console.Out.Flush(); System.Threading.Thread.Sleep(-1); } }", "Hang"));
        MonoRuntime.WriteRuntimeConfig(folder.Path, "Hang");
        var runtime = MonoRuntime.ForExecutable("dotnet", TimeSpan.FromSeconds(5));

        var exception = await Record.ExceptionAsync(() => runtime.RunAsync(program, TestContext.Current.CancellationToken));

        Assert.IsType<FailException>(exception);
        Assert.Contains("did not finish", exception.Message, StringComparison.Ordinal);
        var id = int.Parse(exception.Message.Split('|')[1].Trim(), CultureInfo.InvariantCulture);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(id));
    }
}
