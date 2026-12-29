using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// One row of the hook list. A hook keeps its row as long as its <see cref="Id"/> is in the project: an edit updates the properties in place.
/// Only the list view-model sets them.
/// </summary>
public sealed partial class HookListItemViewModel : ObservableObject
{
    /// <summary>
    /// The title of the group of hooks that have no category.
    /// </summary>
    public const string NoCategory = "(no category)";

    /// <summary>
    /// Creates a row.
    /// </summary>
    /// <param name="id">The hook's identity.</param>
    /// <param name="hookName">The name of the Oxide hook call (not unique).</param>
    /// <param name="name">The unique hook name.</param>
    /// <param name="kind">The kind of the hook.</param>
    /// <param name="typeName">The type the hook targets.</param>
    /// <param name="methodText">The method the hook targets, as <c>Name(ParameterTypes)</c>.</param>
    /// <param name="layerName">The layer the hook comes from.</param>
    /// <param name="flagged">Whether the hook needs review after a game update.</param>
    /// <param name="disabled">Whether the hook is disabled.</param>
    /// <param name="failed">Whether the last patch run failed on this hook.</param>
    /// <param name="assemblyName">The assembly the hook targets: the file the list is grouped by.</param>
    /// <param name="category">The category of the hook (null or blank when it has none); the list groups the hooks of a file by it.</param>
    /// <param name="deprecated">Whether the hook is deprecated (a Simple hook with a deprecation notice).</param>
    /// <exception cref="ArgumentNullException">A string argument is null.</exception>
    public HookListItemViewModel(
        HookId id,
        string hookName,
        string name,
        HookKind kind,
        string typeName,
        string methodText,
        string layerName,
        bool flagged,
        bool disabled,
        bool failed,
        string assemblyName = "",
        string? category = null,
        bool deprecated = false)
    {
        ArgumentNullException.ThrowIfNull(hookName);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(methodText);
        ArgumentNullException.ThrowIfNull(layerName);
        ArgumentNullException.ThrowIfNull(assemblyName);

        Id = id;
        HookName = hookName;
        Name = name;
        Kind = kind;
        TypeName = typeName;
        MethodText = methodText;
        LayerName = layerName;
        Flagged = flagged;
        Disabled = disabled;
        Failed = failed;
        AssemblyName = assemblyName;
        Category = category ?? string.Empty;
        IsDeprecated = deprecated;
        LayerFileName = string.Empty;
        ChainCount = 1;
        SortName = name;
    }

    /// <summary>
    /// The hook's identity; it never changes for a row.
    /// </summary>
    public HookId Id { get; }

    /// <summary>
    /// The name of the Oxide hook call (not unique).
    /// </summary>
    [ObservableProperty]
    public partial string HookName { get; private set; }

    /// <summary>
    /// The unique hook name: what the row calls the hook.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial string Name { get; private set; }

    /// <summary>
    /// The kind of the hook.
    /// </summary>
    [ObservableProperty]
    public partial HookKind Kind { get; private set; }

    /// <summary>
    /// The assembly (the file) the hook targets: the first key the list is grouped by.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileKey))]
    [NotifyPropertyChangedFor(nameof(CategoryKey))]
    public partial string AssemblyName { get; private set; }

    /// <summary>
    /// The category the list shows the hook under: its own, or for a clone that of the first hook of its chain; empty when it has none (never null).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CategoryGroup))]
    [NotifyPropertyChangedFor(nameof(CategoryKey))]
    public partial string Category { get; private set; }

    /// <summary>
    /// The type the hook targets.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial string TypeName { get; private set; }

    /// <summary>
    /// The method the hook targets as <c>Name(ParameterTypes)</c>, with the namespaces of the parameter types left out.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial string MethodText { get; private set; }

    /// <summary>
    /// The name of the layer the hook comes from in the resolved project.
    /// </summary>
    [ObservableProperty]
    public partial string LayerName { get; private set; }

    /// <summary>
    /// Whether the hook needs review after a game update.
    /// </summary>
    [ObservableProperty]
    public partial bool Flagged { get; private set; }

    /// <summary>
    /// Whether the hook is disabled.
    /// </summary>
    [ObservableProperty]
    public partial bool Disabled { get; private set; }

    /// <summary>
    /// Whether the hook is a Simple hook with a deprecation notice.
    /// </summary>
    [ObservableProperty]
    public partial bool IsDeprecated { get; private set; }

    /// <summary>
    /// The second key the list is grouped by: the trimmed <see cref="Category"/>, or <see cref="NoCategory"/> when the hook has none.
    /// </summary>
    public string CategoryGroup => Category.Trim() is { Length: > 0 } trimmed ? trimmed : NoCategory;

    /// <summary>
    /// The key path of the file group of the hook, see <see cref="HookGroupState.FileKey"/>.
    /// </summary>
    public string FileKey => HookGroupState.FileKey(AssemblyName);

    /// <summary>
    /// The key path of the category group of the hook, see <see cref="HookGroupState.CategoryKey"/>.
    /// </summary>
    public string CategoryKey => HookGroupState.CategoryKey(AssemblyName, CategoryGroup);

    /// <summary>
    /// Whether the last patch run failed on this hook; set through <see cref="HookListViewModel.SetFailedHooks"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool Failed { get; internal set; }

    /// <summary>
    /// The file name of the layer the hook comes from (<see cref="ProjectSession.LayerFileNames"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial string LayerFileName { get; private set; }

    /// <summary>
    /// Whether the row names its layer file: the hook is not from the first one.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowsLayerFile { get; private set; }

    /// <summary>
    /// Whether a layer file under the one of the hook has it too.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOverride { get; private set; }

    /// <summary>
    /// Whether the hook has a change that no save has written (<see cref="ProjectSession.IsSaved"/>).
    /// </summary>
    [ObservableProperty]
    public partial bool IsUnsaved { get; private set; }

    /// <summary>
    /// The place of the hook among the hooks on its method, in the order they are applied, from 0.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial int ChainPosition { get; private set; }

    /// <summary>
    /// How many hooks are on the method of the hook, itself included.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial int ChainCount { get; private set; }

    /// <summary>
    /// The hooks on the method by their unique names, in the order they are applied; null when the hook is alone on it.
    /// </summary>
    [ObservableProperty]
    public partial string? ChainToolTip { get; private set; }

    /// <summary>
    /// Whether the row hangs under an earlier hook of its method that the list shows in the same file and category.
    /// </summary>
    [ObservableProperty]
    public partial bool IsNested { get; private set; }

    /// <summary>
    /// Whether the row says how many hooks its method has: it is the first of them the list shows, and there are more.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowsChainCount { get; private set; }

    /// <summary>
    /// Whether the filter of the list does not match the hook, which is shown because another hook of its chain matches.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial bool IsFilteredOut { get; internal set; }

    /// <summary>
    /// The name the row sorts by inside its category: its unique name, or that of the row it hangs under, which keeps the rows of one method together.
    /// </summary>
    [ObservableProperty]
    public partial string SortName { get; private set; }

    /// <summary>
    /// The unique name, the layer file and the method, the place among the hooks of the method when there are several, and a note when the filter does not match the hook.
    /// </summary>
    public string ToolTip
    {
        get
        {
            var text = $"{Name} · {LayerFileName} · {TypeName}::{MethodText}";

            if (ChainCount > 1)
            {
                text = string.Create(CultureInfo.InvariantCulture, $"{text} · {ChainPosition + 1} of {ChainCount} on this method");
            }

            return IsFilteredOut ? $"{text} · outside the filter" : text;
        }
    }

    /// <summary>
    /// A number the rows of one method share.
    /// </summary>
    internal int Chain { get; private set; }

    /// <summary>
    /// What the row was built from; the list compares it with the next resolved hook to find the rows that changed.
    /// </summary>
    internal ResolvedHook? Source { get; private set; }

    /// <summary>
    /// Builds the row of a resolved hook.
    /// </summary>
    internal static HookListItemViewModel From(ResolvedHook resolved)
    {
        var hook = resolved.Hook;

        return new HookListItemViewModel(hook.Id, hook.HookName, hook.Name, HookEdits.KindOf(hook), hook.TypeName, FormatMethod(hook.Signature), resolved.LayerName, hook.Flagged, hook.Disabled, false, hook.AssemblyName, hook.Category, IsDeprecatedHook(hook))
        {
            Source = resolved,
        };
    }

    /// <summary>
    /// Takes the category the list shows the hook under; true when it is another one than before.
    /// </summary>
    internal bool ShowCategory(string? category)
    {
        var text = category ?? string.Empty;
        if (string.Equals(text, Category, StringComparison.Ordinal))
        {
            return false;
        }

        Category = text;

        return true;
    }

    /// <summary>
    /// Takes what the session knows beside the hook itself: the name of its layer file and whether it is saved.
    /// </summary>
    internal void ShowState(string layerFileName, bool saved)
    {
        LayerFileName = layerFileName;
        ShowsLayerFile = Source is { LayerIndex: > 0 };
        IsOverride = Source is { OverriddenLayerIndex: not null };
        IsUnsaved = !saved;
    }

    /// <summary>
    /// Takes the place of the hook among the hooks on its method.
    /// </summary>
    internal void Link(int chain, int position, int count, string? toolTip)
    {
        Chain = chain;
        ChainPosition = position;
        ChainCount = count;
        ChainToolTip = toolTip;
    }

    /// <summary>
    /// Places the row under <paramref name="head"/>, which is the row itself when it stands on its own.
    /// </summary>
    internal void Place(HookListItemViewModel head, bool showsChainCount)
    {
        SortName = head.Name;
        IsNested = !ReferenceEquals(head, this);
        ShowsChainCount = showsChainCount;
    }

    /// <summary>
    /// Updates the properties from a changed resolved hook with the same id; <see cref="Failed"/> is not touched.
    /// </summary>
    internal void Refresh(ResolvedHook resolved)
    {
        var hook = resolved.Hook;
        Source = resolved;
        HookName = hook.HookName;
        Name = hook.Name;
        Kind = HookEdits.KindOf(hook);
        AssemblyName = hook.AssemblyName;
        TypeName = hook.TypeName;
        MethodText = FormatMethod(hook.Signature);
        LayerName = resolved.LayerName;
        Flagged = hook.Flagged;
        Disabled = hook.Disabled;
        IsDeprecated = IsDeprecatedHook(hook);
    }

    private static bool IsDeprecatedHook(HookDefinition hook) => hook is SimpleHook { Deprecation: not null };

    /// <summary>
    /// <c>Hurt(Single, String)</c>: the method name and the parameter types without their namespaces (<c>System.Collections.Generic.List`1&lt;System.String&gt;</c>
    /// becomes <c>List`1&lt;String&gt;</c>).
    /// </summary>
    internal static string FormatMethod(MethodSignature signature)
    {
        var builder = new StringBuilder(signature.Name.Length + 24);
        builder.Append(signature.Name).Append('(');
        var first = true;
        foreach (var parameter in signature.Parameters.IsDefault ? [] : signature.Parameters)
        {
            if (!first)
            {
                builder.Append(", ");
            }

            first = false;
            AppendShortTypeName(builder, parameter);
        }

        return builder.Append(')').ToString();
    }

    /// <summary>
    /// A return type as C# writes it in a declaration: the keyword of a built-in type, otherwise the name without namespaces.
    /// </summary>
    internal static string FormatReturnType(string typeName)
    {
        var keyword = typeName switch
        {
            "System.Void" => "void",
            "System.Boolean" => "bool",
            "System.Byte" => "byte",
            "System.SByte" => "sbyte",
            "System.Char" => "char",
            "System.Decimal" => "decimal",
            "System.Double" => "double",
            "System.Single" => "float",
            "System.Int32" => "int",
            "System.UInt32" => "uint",
            "System.Int64" => "long",
            "System.UInt64" => "ulong",
            "System.Int16" => "short",
            "System.UInt16" => "ushort",
            "System.Object" => "object",
            "System.String" => "string",
            _ => null,
        };
        if (keyword is not null)
        {
            return keyword;
        }

        var builder = new StringBuilder(typeName.Length);
        AppendShortTypeName(builder, typeName);

        return builder.ToString();
    }

    private static void AppendShortTypeName(StringBuilder builder, string typeName)
    {
        // A run of name characters that ends in a dot is a namespace (or an enclosing namespace-like part): drop it together with the dot.
        var segmentStart = builder.Length;
        foreach (var c in typeName)
        {
            switch (c)
            {
                case '.':
                    builder.Length = segmentStart;
                    break;
                case '<' or '>' or ',' or '[' or ']' or '&' or '*' or '/' or ' ':
                    builder.Append(c);
                    segmentStart = builder.Length;
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }
    }
}
