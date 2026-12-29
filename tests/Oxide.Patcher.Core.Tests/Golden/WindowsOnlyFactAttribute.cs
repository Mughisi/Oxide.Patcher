using System.Runtime.CompilerServices;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// A fact that runs on Windows only and is skipped with a message elsewhere: the golden comparison runs the legacy tool, a .NET Framework
/// WinForms program.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    /// <summary>
    /// Creates the attribute; on any other platform than Windows the test is skipped.
    /// </summary>
    /// <param name="sourceFilePath">Filled in by the compiler.</param>
    /// <param name="sourceLineNumber">Filled in by the compiler.</param>
    public WindowsOnlyFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = WindowsOnly.Reason;
        }
    }
}

/// <summary>
/// A theory that runs on Windows only, see <see cref="WindowsOnlyFactAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class WindowsOnlyTheoryAttribute : TheoryAttribute
{
    /// <summary>
    /// Creates the attribute; on any other platform than Windows the test is skipped.
    /// </summary>
    /// <param name="sourceFilePath">Filled in by the compiler.</param>
    /// <param name="sourceLineNumber">Filled in by the compiler.</param>
    public WindowsOnlyTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = WindowsOnly.Reason;
        }
    }
}

/// <summary>
/// The skip message of the Windows-only attributes.
/// </summary>
internal static class WindowsOnly
{
    public const string Reason = "Windows only: the golden comparison runs the legacy tool (a .NET Framework WinForms program)";
}
