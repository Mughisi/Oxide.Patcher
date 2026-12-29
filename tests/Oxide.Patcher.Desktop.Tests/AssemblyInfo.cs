using Xunit;

// WPF allows one Application per process and ties every window to the thread that made it; the tests share the process, so they run one after another
// (every test of the assembly is in one collection, and the tests of a collection do not run in parallel).
[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

// The test that creates and shuts down the WPF Application must run last (see ApplicationLastOrderer).
[assembly: TestClassOrderer(typeof(Oxide.Patcher.Desktop.Tests.ApplicationLastOrderer))]
