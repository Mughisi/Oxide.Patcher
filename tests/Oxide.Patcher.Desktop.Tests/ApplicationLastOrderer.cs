using Xunit.Sdk;
using Xunit.v3;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Runs the test class <see cref="ApplicationTests"/> after every other test class. WPF allows one <see cref="System.Windows.Application"/> per process, and once it has been shut down the
/// process can no longer create windows ("The Application object is being shut down"): the test that creates and shuts the application down has to run last.
/// </summary>
public sealed class ApplicationLastOrderer : ITestClassOrderer
{
    /// <inheritdoc />
    public IReadOnlyCollection<TTestClass?> OrderTestClasses<TTestClass>(IReadOnlyCollection<TTestClass?> testClasses)
        where TTestClass : ITestClass =>
        [.. testClasses.OrderBy(static test => string.Equals(test?.TestClassName, typeof(ApplicationTests).FullName, StringComparison.Ordinal) ? 1 : 0)];
}
