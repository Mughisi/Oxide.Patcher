using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What a row of the code tree is.
/// </summary>
public enum CodeNodeKind
{
    /// <summary>
    /// An assembly of the game folder.
    /// </summary>
    Assembly,

    /// <summary>
    /// A namespace of an assembly; the global one has an empty name.
    /// </summary>
    Namespace,

    /// <summary>
    /// A type, nested ones included.
    /// </summary>
    Type,

    /// <summary>
    /// A method, constructors and accessors included.
    /// </summary>
    Method,

    /// <summary>
    /// A field.
    /// </summary>
    Field,

    /// <summary>
    /// A property or indexer.
    /// </summary>
    Property,

    /// <summary>
    /// An event.
    /// </summary>
    Event,

    /// <summary>
    /// The placeholder under a node whose children are not there yet.
    /// </summary>
    Loading,

    /// <summary>
    /// The only row under a node that has nothing to show; <see cref="CodeNodeViewModel.Display"/> says why.
    /// </summary>
    Message,
}
