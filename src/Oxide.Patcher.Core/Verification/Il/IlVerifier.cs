using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ILVerify;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using VerifierError = Oxide.Patcher.Verification.Models.VerifierError;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// Verifies methods with ILVerify (<c>Microsoft.ILVerification</c>). The assembly is serialised in memory (as the engine writes it) and every
/// assembly it references is read from the reference folder by file name (<c>Name.dll</c>), so a game is verified against its own managed
/// folder, never against the runtime the tool runs on. The system library is <c>mscorlib</c> when the folder has one (Unity and Mono games),
/// otherwise the core library the assembly itself references (<c>System.Runtime</c> for an assembly built for .NET).
/// </summary>
/// <remarks>
/// Nothing expected throws: a method ILVerify cannot verify (a referenced assembly or type it cannot load, an error inside ILVerify, an assembly
/// that cannot be serialised) gets one error with <see cref="VerifierError.NotVerifiedCode"/> and the reason as its message.
/// </remarks>
public sealed class IlVerifier : IMethodVerifier
{
    private const string _mscorlib = "mscorlib";

    private readonly IAssemblySource _references;

    /// <summary>
    /// Creates a verifier.
    /// </summary>
    /// <param name="references">Where the referenced assemblies are read from, by file name (<c>Name.dll</c>).</param>
    public IlVerifier(IAssemblySource references)
    {
        ArgumentNullException.ThrowIfNull(references);

        _references = references;
    }

    /// <inheritdoc/>
    public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(methods);

        var targets = methods.ToList();
        if (targets.Count == 0)
        {
            return [];
        }

        ct.ThrowIfCancellationRequested();

        byte[] image;
        // A method with locals is verified as if its init-locals flag were set: without it ILVerify reports the first load of a local as an error
        // and leaves everything reached only through that block unchecked. The flag is set for the in-memory image only and put back afterwards.
        var cleared = targets.Where(m => m.HasBody && m.Body.HasVariables && !m.Body.InitLocals).ToList();
        try
        {
            foreach (var method in cleared)
            {
                method.Body.InitLocals = true;
            }

            using var stream = new MemoryStream();
            assembly.Write(stream, new WriterParameters { DeterministicMvid = true });
            image = stream.ToArray();
        }
#pragma warning disable CA1031 // Cecil throws many exception types for an assembly it cannot write; each means "not verified", not a crash.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return NotVerified(targets, $"the assembly could not be serialised: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            foreach (var method in cleared)
            {
                method.Body.InitLocals = false;
            }
        }

        // Tokens are read after the write: Cecil gives every member its token in the written image.
        var handles = targets.Select(m => (Method: m, Handle: MetadataTokens.MethodDefinitionHandle(m.MetadataToken.ToInt32()))).ToList();
        using var resolver = new Resolver(assembly.Name.Name, image, _references);
        try
        {
            var verifier = new Verifier(resolver, new VerifierOptions { SanityChecks = true });
            verifier.SetSystemModuleName(new AssemblyNameInfo(SystemModuleName(assembly)));
            var errors = ImmutableArray.CreateBuilder<VerifierError>();
            foreach (var (method, handle) in handles)
            {
                ct.ThrowIfCancellationRequested();

                errors.AddRange(VerifyMethod(verifier, resolver.Main, method, handle));
            }

            return errors.ToImmutable();
        }
#pragma warning disable CA1031 // ILVerify throws for a system library it cannot load before any method is looked at; that means "not verified".
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
#pragma warning restore CA1031
        {
            return NotVerified(targets, Describe(ex));
        }
    }

    private static List<VerifierError> VerifyMethod(Verifier verifier, PEReader main, MethodDefinition method, MethodDefinitionHandle handle)
    {
        var name = method.FullName;
        var errors = new List<VerifierError>();
        try
        {
            foreach (var result in verifier.Verify(main, handle))
            {
                errors.Add(ToError(name, result));
            }
        }
#pragma warning disable CA1031 // A failure inside ILVerify on one method means that method is not verified; the others still are.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return [new VerifierError(name, VerifierError.NotVerifiedCode, Describe(ex))];
        }

        // ILVerify reports a type or assembly it could not load as a result without an error code: the method was not verified.
        var unverifiable = errors.FirstOrDefault(e => e.Code == nameof(ILVerify.VerifierError.None));

        return unverifiable is null ? errors : [unverifiable with { Code = VerifierError.NotVerifiedCode }];
    }

    private static VerifierError ToError(string method, VerificationResult result)
    {
        var arguments = result.ErrorArguments ?? [];
        string message;
        try
        {
            message = result.Args is { Length: > 0 } args ? string.Format(CultureInfo.InvariantCulture, result.Message, args) : result.Message;
        }
        catch (FormatException)
        {
            message = result.Message;
        }

        var details = string.Join(", ", arguments.Select(a => $"{a.Name}={a.Value}"));
        var stable = string.Join(", ", arguments
            .Where(a => !a.Name.Contains("Offset", StringComparison.OrdinalIgnoreCase) && !a.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
            .Select(a => $"{a.Name}={a.Value}"));
        var text = details.Length == 0 ? $"{result.Code}: {message}" : $"{result.Code}: {message} ({details})";
        object? Argument(string name) => arguments.FirstOrDefault(a => a.Name == name)?.Value;

        return new VerifierError(method, result.Code.ToString(), text)
        {
            Arguments = stable,
            ILOffset = Argument("Offset") as int?,
            Found = Argument("Found")?.ToString(),
            Expected = Argument("Expected")?.ToString(),
        };
    }

    /// <summary>
    /// The system library ILVerify takes the primitive types from.
    /// </summary>
    private string SystemModuleName(AssemblyDefinition assembly)
    {
        if (_references.Exists(_mscorlib + ".dll"))
        {
            return _mscorlib;
        }

        return assembly.MainModule.TypeSystem.CoreLibrary is AssemblyNameReference core ? core.Name : _mscorlib;
    }

    private static ImmutableArray<VerifierError> NotVerified(IEnumerable<MethodDefinition> methods, string reason) =>
        [.. methods.Select(m => new VerifierError(m.FullName, VerifierError.NotVerifiedCode, reason))];

    private static string Describe(Exception ex) => $"ILVerify could not verify it: {ex.GetType().Name}: {ex.Message}";

    /// <summary>
    /// Gives ILVerify the verified image for its own name and every other assembly from the reference folder; caches what it read.
    /// </summary>
    private sealed class Resolver : IResolver, IDisposable
    {
        private readonly IAssemblySource _references;
        private readonly Dictionary<string, PEReader?> _cache = new(StringComparer.OrdinalIgnoreCase);

        public Resolver(string mainName, byte[] image, IAssemblySource references)
        {
            _references = references;
            Main = new PEReader(ImmutableArray.Create(image));
            _cache[mainName] = Main;
        }

        public PEReader Main { get; }

        public PEReader? ResolveAssembly(AssemblyNameInfo assemblyName)
        {
            var name = assemblyName.Name;
            if (_cache.TryGetValue(name, out var cached))
            {
                return cached;
            }

            PEReader? reader = null;
            var file = name + ".dll";
            try
            {
                if (_references.Exists(file))
                {
                    using var stream = _references.OpenRead(file);
                    reader = new PEReader(ImmutableArray.Create(AssemblyReading.ReadAll(stream)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                reader = null; // not loadable: ILVerify reports the method as not verifiable
            }

            _cache[name] = reader;

            return reader;
        }

        public PEReader? ResolveModule(AssemblyNameInfo referencingAssembly, string fileName) => null;

        public void Dispose()
        {
            foreach (var reader in _cache.Values)
            {
                reader?.Dispose();
            }

            _cache.Clear();
        }
    }
}
