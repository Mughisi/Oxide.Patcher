namespace Oxide.Patcher.Models;

/// <summary>
/// Kind of operand of a modify-hook instruction. The names and their order match the legacy files; written as a name in files.
/// </summary>
#pragma warning disable CA1720 // Identifier contains type name: the names are fixed by the .opj file format.
public enum OpType
{
    /// <summary>
    /// No operand.
    /// </summary>
    None,

    /// <summary>
    /// A byte.
    /// </summary>
    Byte,

    /// <summary>
    /// A signed byte.
    /// </summary>
    SByte,

    /// <summary>
    /// A 32-bit integer.
    /// </summary>
    Int32,

    /// <summary>
    /// A 64-bit integer.
    /// </summary>
    Int64,

    /// <summary>
    /// A single-precision float.
    /// </summary>
    Single,

    /// <summary>
    /// A double-precision float.
    /// </summary>
    Double,

    /// <summary>
    /// A string.
    /// </summary>
    String,

    /// <summary>
    /// A string used as written.
    /// </summary>
    VerbatimString,

    /// <summary>
    /// A branch target instruction.
    /// </summary>
    Instruction,

    /// <summary>
    /// A local variable.
    /// </summary>
    Variable,

    /// <summary>
    /// A parameter.
    /// </summary>
    Parameter,

    /// <summary>
    /// A field reference.
    /// </summary>
    Field,

    /// <summary>
    /// A method reference.
    /// </summary>
    Method,

    /// <summary>
    /// A generic instance method reference.
    /// </summary>
    Generic,

    /// <summary>
    /// A type reference.
    /// </summary>
    Type,

    /// <summary>
    /// A local variable by index.
    /// </summary>
    VariableIndex
}
