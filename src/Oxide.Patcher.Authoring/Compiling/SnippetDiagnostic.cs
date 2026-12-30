namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// A message about the C# code of a hook.
/// </summary>
/// <remarks>
/// A message that belongs to no place in the code, such as one about the target method, stands at line 1, column 1.
/// </remarks>
/// <param name="Line">The line within the code, counted from 1.</param>
/// <param name="Column">The column within the line, counted from 1; the end of a line is one past its last character.</param>
/// <param name="Code">The compiler's code (<c>CS....</c>) or one of <see cref="SnippetCodes"/>.</param>
/// <param name="Message">What is wrong, in words that do not mention the generated code around the snippet.</param>
/// <param name="IsError">True when the code cannot be used; false for a warning.</param>
public sealed record SnippetDiagnostic(int Line, int Column, string Code, string Message, bool IsError);
