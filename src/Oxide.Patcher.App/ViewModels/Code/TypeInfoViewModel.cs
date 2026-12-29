using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// The content of a type tab: one type of the game, its declaration and its members. It reads again when the game folder changes and when the code
/// service says the files of the folder were forgotten (<see cref="IGameCodeService.Invalidated"/>). The members the compiler made are left out, unless it
/// made the type itself.
/// </summary>
/// <remarks>
/// Not thread-safe: every member is used from the UI thread, and <see cref="IGameCodeService.Invalidated"/> must be raised on it; no
/// <c>ConfigureAwait(false)</c> is used because properties are touched after an await. Call <see cref="Dispose"/> when the tab is closed.
/// </remarks>
public sealed partial class TypeInfoViewModel : ObservableObject, IDisposable
{
    private static readonly (MemberKind Kind, string Title)[] _groups =
    [
        (MemberKind.Method, "Methods"),
        (MemberKind.Field, "Fields"),
        (MemberKind.Property, "Properties"),
        (MemberKind.Event, "Events"),
        (MemberKind.NestedType, "Nested types"),
    ];

    private readonly ProjectSession _session;
    private readonly IGameCodeService _code;
    private readonly Action<MethodKey> _openMethod;
    private readonly Action<string, string> _openType;
    private CancellationTokenSource? _loadCts;
    private string? _loadedFolder;

    // The assembly that defines the type, which the requested one may forward to.
    private string _home;
    private bool _disposed;

    internal TypeInfoViewModel(
        string assembly,
        string fullName,
        ProjectSession session,
        IGameCodeService code,
        Action<MethodKey> openMethod,
        Action<string, string> openType)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(fullName);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(openMethod);
        ArgumentNullException.ThrowIfNull(openType);

        Assembly = assembly;
        FullName = fullName;
        _home = assembly;
        _session = session;
        _code = code;
        _openMethod = openMethod;
        _openType = openType;
        session.Changed += OnSessionChanged;
        code.Invalidated += OnGameFilesInvalidated;
    }

    /// <summary>
    /// The assembly file name.
    /// </summary>
    public string Assembly { get; }

    /// <summary>
    /// The Cecil full name of the type, nested types written <c>Outer/Inner</c>.
    /// </summary>
    public string FullName { get; }

    /// <summary>
    /// The C# header of the type; empty until it is read.
    /// </summary>
    [ObservableProperty]
    public partial string Declaration { get; private set; } = string.Empty;

    /// <summary>
    /// The members, one group for each kind the type has.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<TypeMemberGroup> Members { get; private set; } = [];

    /// <summary>
    /// Why the type is not shown; null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// True while the type is read.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>
    /// Cancels the read in flight and stops following the project. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _code.Invalidated -= OnGameFilesInvalidated;
        _loadCts?.Cancel();
    }

    /// <summary>
    /// Reads the type; a read that is running is cancelled. Does nothing after <see cref="Dispose"/>.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try
        {
            await ReadAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded or closed: nobody wants the result.
        }
#pragma warning disable CA1031 // Whatever reading the assembly throws is shown; the editor goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            if (!cts.IsCancellationRequested)
            {
                Show("The type could not be read: " + ex.Message.ReplaceLineEndings(" "));
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                IsLoading = false;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Opens the method of a member, or its nested type. A field has nothing to open.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open(TypeMemberViewModel? member)
    {
        if (member?.Method is { } method)
        {
            _openMethod(method);
        }
        else if (member?.TypeFullName is { } type)
        {
            _openType(_home, type);
        }
    }

    private static bool CanOpen(TypeMemberViewModel? member) => member is { Method: not null } or { TypeFullName: not null };

    private async Task ReadAsync(CancellationToken ct)
    {
        var folder = _session.ResolveFolder(_session.Project.TargetDirectory);
        _loadedFolder = folder;
        if (MethodListingViewModel.FolderProblem(folder, "the type") is { } problem)
        {
            Show(problem);

            return;
        }

        if (_code.BrowserFor(folder) is not { } browser)
        {
            Show($"The game folder does not exist: {folder}. Set it in the project settings to see the type.");

            return;
        }

        IsLoading = true;
        Message = null;
        var summary = await Task.Run(() => browser.DescribeTypeAsync(Assembly, FullName, ct).AsTask(), ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();

        if (summary is null)
        {
            Show($"The type {FullName} was not found in {Assembly}.");

            return;
        }

        var members = await Task.Run(() => browser.MembersAsync(summary.AssemblyName, FullName, summary.IsCompilerGenerated, ct).AsTask(), ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();

        _home = summary.AssemblyName;
        Declaration = summary.Declaration;
        Members = Group(members);
    }

    private void Show(string message)
    {
        Declaration = string.Empty;
        Members = [];
        Message = message;
    }

    private ImmutableArray<TypeMemberGroup> Group(ImmutableArray<MemberSummary> members)
    {
        // The first method of each name: the accessors of a property or event are found by theirs.
        var methods = new Dictionary<string, MethodKey>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (member is { Kind: MemberKind.Method, Signature: { } signature })
            {
                methods.TryAdd(member.Name, new MethodKey(_home, FullName, signature));
            }
        }

        return
        [
            .. _groups
                .Select(group => new TypeMemberGroup(
                    group.Title,
                    group.Kind,
                    [.. members.Where(member => member.Kind == group.Kind).Select(member => ToViewModel(member, methods))]))
                .Where(static group => !group.Members.IsEmpty),
        ];
    }

    private TypeMemberViewModel ToViewModel(MemberSummary member, Dictionary<string, MethodKey> methods)
    {
        MethodKey? method = member.Kind switch
        {
            MemberKind.Method when member.Signature is { } signature => new MethodKey(_home, FullName, signature),
            MemberKind.Property => Accessor(member.Name, methods, "get_", "set_"),
            MemberKind.Event => Accessor(member.Name, methods, "add_", "remove_"),
            _ => null,
        };
        var nested = member.Kind == MemberKind.NestedType ? FullName + "/" + member.Name : null;

        return new TypeMemberViewModel(member.Kind, member.Name, member.Display, method, nested);
    }

    // An explicit interface implementation is named Namespace.IFoo.Name, and its accessor Namespace.IFoo.get_Name.
    private static MethodKey? Accessor(string name, Dictionary<string, MethodKey> methods, string first, string second)
    {
        var dot = name.LastIndexOf('.') + 1;
        var (prefix, simple) = (name[..dot], name[dot..]);

        return methods.TryGetValue(prefix + first + simple, out var found) || methods.TryGetValue(prefix + second + simple, out found) ? found : null;
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (_loadedFolder is not null && !string.Equals(_loadedFolder, _session.ResolveFolder(_session.Project.TargetDirectory), StringComparison.Ordinal))
        {
            LoadCommand.Execute(null);
        }
    }

    private void OnGameFilesInvalidated(object? sender, string gameFolder)
    {
        if (_loadedFolder is { } folder && Path.IsPathFullyQualified(folder) && GameFolderLock.IsSameFolder(folder, gameFolder))
        {
            LoadCommand.Execute(null);
        }
    }
}
