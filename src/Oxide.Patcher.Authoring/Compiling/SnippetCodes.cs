namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// The codes of the <see cref="SnippetDiagnostic"/>s that do not come from the C# compiler.
/// </summary>
public static class SnippetCodes
{
    /// <summary>
    /// C# code cannot be compiled for the target method, for example because its type is a struct.
    /// </summary>
    public const string UnsupportedTarget = "OXS0001";

    /// <summary>
    /// The code uses a part of C# that cannot be moved into a game method.
    /// </summary>
    public const string UnsupportedCode = "OXS0002";

    /// <summary>
    /// The code does not stand on its own: a stray closing brace, a preprocessor directive or a reserved name.
    /// </summary>
    public const string InvalidCode = "OXS0003";

    /// <summary>
    /// A using is not the name of a namespace.
    /// </summary>
    public const string InvalidUsing = "OXS0004";

    /// <summary>
    /// A local of the hook does not exist in the method, or its name or type cannot be used in C#.
    /// </summary>
    public const string InvalidLocal = "OXS0005";
}
