using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// A read-only view of the instructions a hook's injection index counts against: a method body as Cecil read it (<c>IndexBase.Original</c>, or a
/// method with no earlier hook), or a weaver that earlier hooks of the method were applied to (<c>IndexBase.Modified</c>, the legacy meaning).
/// </summary>
public sealed class AnchorBody
{
    private string[]? _tokens;

    private AnchorBody(MethodDefinition method, IReadOnlyList<Instruction> instructions, IReadOnlyList<VariableDefinition> variables)
    {
        Method = method;
        Instructions = instructions;
        Variables = variables;
    }

    /// <summary>
    /// The method; its parameters name the <c>ldarg</c> operands.
    /// </summary>
    public MethodDefinition Method { get; }

    /// <summary>
    /// The instructions, in order.
    /// </summary>
    public IReadOnlyList<Instruction> Instructions { get; }

    /// <summary>
    /// The local variables, in order; they name the <c>ldloc</c>/<c>stloc</c> operands.
    /// </summary>
    public IReadOnlyList<VariableDefinition> Variables { get; }

    /// <summary>
    /// The body of <paramref name="method"/> as it is; empty for a method without a body.
    /// </summary>
    /// <param name="method">The method. Reading its body can throw for corrupt metadata (Cecil reads lazily).</param>
    /// <returns>The view.</returns>
    public static AnchorBody Of(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        return method.HasBody
            ? new AnchorBody(method, [.. method.Body.Instructions], [.. method.Body.Variables])
            : new AnchorBody(method, [], []);
    }

    /// <summary>
    /// The current instructions of <paramref name="weaver"/>; the view follows later changes of the weaver only through a new view.
    /// </summary>
    /// <param name="weaver">The weaver.</param>
    /// <param name="method">The method the weaver was made from.</param>
    /// <returns>The view.</returns>
    public static AnchorBody Of(ILWeaver weaver, MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(weaver);
        ArgumentNullException.ThrowIfNull(method);

        return new AnchorBody(method, [.. weaver.Instructions], [.. weaver.Variables]);
    }

    /// <summary>
    /// The normalised token of every instruction (<see cref="ContextFingerprint"/>), computed once.
    /// </summary>
    internal string[] Tokens => _tokens ??= ContextTokens.Of(this);
}
