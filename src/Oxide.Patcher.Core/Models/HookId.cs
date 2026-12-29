using System.Security.Cryptography;
using System.Text;

namespace Oxide.Patcher.Models;

/// <summary>
/// Stable identity of a hook: a hash of (assembly, type, method signature, unique hook name).
/// </summary>
/// <param name="Value">The 16 character lower-case hex identity.</param>
public readonly record struct HookId(string Value)
{
    /// <summary>
    /// Computes the identity of a hook: the first 16 lower-case hex characters of a SHA-256 over the length-prefixed UTF-8 parts. It does not depend on culture or machine.
    /// </summary>
    /// <param name="assembly">Assembly name the hook targets.</param>
    /// <param name="type">Type name, nested types written <c>Outer/Inner</c>.</param>
    /// <param name="signature">Signature of the hooked method.</param>
    /// <param name="name">The unique hook name (not the display <c>HookName</c>).</param>
    /// <returns>The hook identity.</returns>
    public static HookId From(string assembly, string type, MethodSignature signature, string name)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(name);

        using var buffer = new MemoryStream();
        WriteString(buffer, assembly);
        WriteString(buffer, type);
        WriteInt(buffer, (int)signature.Exposure);
        WriteString(buffer, signature.ReturnType);
        WriteString(buffer, signature.Name);
        var parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;
        WriteInt(buffer, parameters.Length);
        foreach (var parameter in parameters)
        {
            WriteString(buffer, parameter);
        }

        WriteString(buffer, name);

        var hash = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));

        return new HookId(Convert.ToHexStringLower(hash)[..16]);
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    private static void WriteInt(MemoryStream buffer, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        buffer.Write(bytes);
    }

    private static void WriteString(MemoryStream buffer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt(buffer, bytes.Length);
        buffer.Write(bytes);
    }
}
