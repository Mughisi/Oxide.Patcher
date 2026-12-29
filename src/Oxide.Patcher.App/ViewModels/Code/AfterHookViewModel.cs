using System.Collections.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// The method with the followed hook in it (<see cref="CodeStage.After"/>): the decompiled code and the IL, with what the hook added marked. It is only for looking:
/// a line and an instruction select each other, and nothing can be picked. One stands for one state of the hook; a change of it makes another.
/// </summary>
public sealed partial class AfterHookViewModel : ObservableObject, IDisposable
{
    private readonly DecompiledMethod _code;

    internal AfterHookViewModel(DecompiledMethod code, ImmutableArray<CodeLine> lines, MethodListingViewModel il, string? message)
    {
        _code = code;
        CodeLines = lines;
        Il = il;
        Message = message;
    }

    /// <summary>
    /// The decompiled C#, lines separated by <c>\n</c>.
    /// </summary>
    public string Text => _code.Text;

    /// <summary>
    /// The lines of <see cref="Text"/>; those that are certainly the hook's are <see cref="CodeLineKind.OwnHook"/>. Nothing is drawn in between.
    /// </summary>
    public ImmutableArray<CodeLine> CodeLines { get; }

    /// <summary>
    /// The instructions with the hook in them; the rows it inserted are <see cref="IlRowKind.OwnHook"/>.
    /// </summary>
    public MethodListingViewModel Il { get; }

    /// <summary>
    /// Why nothing, or nothing of the C#, is marked, or why lines do not map to instructions; null when there is nothing to say.
    /// </summary>
    public string? Message { get; }

    /// <summary>
    /// The first line that is marked; null when none is.
    /// </summary>
    public int? FirstAddedLine => CodeLines.FirstOrDefault(static line => line.Kind == CodeLineKind.OwnHook)?.SourceLine;

    /// <summary>
    /// The first instruction that is marked; null when none is.
    /// </summary>
    public int? FirstAddedRow => Il.Rows.FirstOrDefault(static row => row.Kind == IlRowKind.OwnHook)?.Index;

    /// <summary>
    /// The selected line, counted from 1; 0 when none.
    /// </summary>
    [ObservableProperty]
    public partial int SelectedLine { get; private set; }

    /// <summary>
    /// The first and last instruction (both included) of the selected statement; null when none is selected.
    /// </summary>
    [ObservableProperty]
    public partial (int From, int To)? HighlightedIlIndexes { get; private set; }

    /// <summary>
    /// The first and last line (both included) of that statement.
    /// </summary>
    [ObservableProperty]
    public partial (int From, int To)? HighlightedLines { get; private set; }

    /// <summary>
    /// Stops the listing following the project.
    /// </summary>
    public void Dispose() => Il.Dispose();

    [RelayCommand]
    private void SelectLine(int line)
    {
        if (line < 1 || line > _code.LineCount)
        {
            Select(0, null);

            return;
        }

        var statement = _code.StatementAtLine(line);
        Select(line, statement);
        if (statement is not null)
        {
            Il.GoToCommand.Execute(statement.InstructionStart);
        }
    }

    [RelayCommand]
    private void SelectIlRow(ListedInstructionRow? row)
    {
        if (row is null || row.Index < 0 || row.Index >= Il.Rows.Length || !ReferenceEquals(Il.Rows[row.Index], row))
        {
            return;
        }

        var statement = _code.Statements.FirstOrDefault(s => s.InstructionStart <= row.Index && row.Index < s.InstructionEnd);
        Select(statement?.StartLine ?? 0, statement);
    }

    private void Select(int line, StatementSpan? statement)
    {
        SelectedLine = line;
        HighlightedIlIndexes = statement is null ? null : (statement.InstructionStart, statement.InstructionEnd - 1);
        HighlightedLines = statement is null ? null : (statement.StartLine, statement.EndLine);
    }
}
