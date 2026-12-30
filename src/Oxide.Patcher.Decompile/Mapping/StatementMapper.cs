using System.Collections.Immutable;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.Semantics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Patching.Weaving;
using DebugPoint = ICSharpCode.Decompiler.DebugInfo.SequencePoint;
using SwitchSection = ICSharpCode.Decompiler.CSharp.Syntax.SwitchSection;

namespace Oxide.Patcher.Decompile.Mapping;

/// <summary>
/// Builds the statement map of a decompiled method: ILSpy's sequence points (text position to byte offsets) joined with Cecil's instruction list
/// (byte offset to instruction index). Only the points of the method's own function count; a lambda or local function has its own body, whose
/// offsets mean nothing here.
/// </summary>
internal static class StatementMapper
{
    private const string _noInstructions = "The compiler gave this statement no instructions of its own: it is folded into the jump or statement around it.";
    private const string _declarationOnly = "This only declares a variable; it has no instructions.";
    private const string _arrayLoop = "The set-up of this loop has no position in the code, so what stands for this line runs inside the loop, once per element and never for an empty one. Hook the statement before the loop or one inside it.";
    private const string _endlessLoop = "The only instruction of this endless loop's line is the jump back at its end, which runs after a pass and never before the loop. Hook the statement before the loop or one inside it.";
    private const string _badRange = "The decompiler's position for this statement does not match the method's instructions.";
    private const string _afterBrace = "A hook cannot go after this line: it is a brace.";
    private const string _afterJump = "A hook cannot go after this line: it jumps or returns, so nothing runs straight after it.";
    private const string _afterBlock = "A hook cannot go after this line: it heads a condition, a loop or a block.";
    private const string _afterNoStart = "A hook cannot go after this line: where its code starts cannot be told.";

    /// <summary>
    /// Maps a printed syntax tree.
    /// </summary>
    /// <param name="decompiler">The decompiler that produced the tree.</param>
    /// <param name="tree">The tree, printed with a writer that records the locations in it.</param>
    /// <param name="text">The printed text.</param>
    /// <param name="method">The same method as Cecil sees it.</param>
    public static DecompiledMethod Map(CSharpDecompiler decompiler, SyntaxTree tree, string text, MethodDefinition method)
    {
        var instructions = method.Body.Instructions;
        var offsets = instructions.Select(i => i.Offset).ToImmutableArray();
        var codeSize = instructions.Count == 0 ? 0 : instructions[^1].Offset + instructions[^1].GetSize();

        // The tree holds the one requested member; its ILFunction is the method's own, whatever lambdas it contains.
        var declaration = tree.Descendants.OfType<EntityDeclaration>().FirstOrDefault(e => e.Annotation<ILFunction>() is not null);
        var function = declaration?.Annotation<ILFunction>();
        var noMapReason = function switch
        {
            null => "The decompiler did not say which instructions this code stands for.",
            { MoveNextMethod: { } moveNext } => $"This is {(function.IsAsync ? "an async" : "an iterator")} method: the code shown was compiled into '{NameOf(moveNext)}', and this method only creates that object.",
            _ => null
        };
        if (noMapReason is not null)
        {
            return new DecompiledMethod(text, [], Unmapped(tree, declaration, [], [], noMapReason), offsets, codeSize, noMapReason);
        }

        var points = decompiler.CreateSequencePoints(tree).GetValueOrDefault(function!, []).Where(p => !p.IsHidden && p.EndOffset > p.Offset).OrderBy(p => p.Offset).ToArray();
        var depths = StackDepths.Of(method.Body);
        var lines = text.Split('\n');
        var statements = ImmutableArray.CreateBuilder<StatementSpan>();
        var placed = new HashSet<Statement>();
        var rejected = new HashSet<Statement>();
        var owners = new List<(Statement? Owner, HashSet<int> Offsets, int? Start)>();
        foreach (var point in points)
        {
            var owner = OwnerOf(tree, point);
            var start = offsets.BinarySearch(point.Offset);
            var end = point.EndOffset == codeSize ? offsets.Length : offsets.BinarySearch(point.EndOffset);
            if (start < 0 || end < 0)
            {
                if (owner is not null)
                {
                    rejected.Add(owner);
                }

                continue;
            }

            int? entry = null;
            int? ownStart = null;
            var noEntry = LoopHeaderReason(owner, point, points);
            var printed = CodeAt(tree, point, owner, lines);
            if (noEntry is null)
            {
                entry = StatementEntry.Find(instructions, depths, start, end, printed, out noEntry);
                ownStart = entry;
                if (entry is { } found && StatementEntry.UnsafeToHook(method.Body, found) is { } hazard)
                {
                    (entry, noEntry) = (null, hazard);
                }
            }

            statements.Add(new StatementSpan(point.StartLine, point.EndLine, point.Offset, point.EndOffset, start, end, entry) { NoEntryReason = noEntry });
            owners.Add((owner, printed.Offsets, ownStart));
            if (owner is not null)
            {
                placed.Add(owner);
                if (IsHeaderOf(owner, owner.Parent))
                {
                    placed.Add((Statement)owner.Parent!);
                }
            }
        }

        return new DecompiledMethod(text, WithAfter(statements, owners, method.Body, depths), Unmapped(tree, declaration, placed, rejected, null), offsets, codeSize)
        {
            Locals = Locals(declaration!, function!, method.Body.Variables.Count)
        };
    }

    /// <summary>
    /// Says of every statement where a hook after it goes (<see cref="StatementSpan.AfterInstruction"/>). Only a line that is one statement from end to end has such a
    /// place: an expression or a declaration, not the head of a condition, a loop or a block, and not a jump.
    /// </summary>
    private static ImmutableArray<StatementSpan> WithAfter(
        ImmutableArray<StatementSpan>.Builder statements, List<(Statement? Owner, HashSet<int> Offsets, int? Start)> owners, MethodBody body, ImmutableArray<int> depths)
    {
        var exit = new StatementExit(body, depths);
        var result = ImmutableArray.CreateBuilder<StatementSpan>(statements.Count);
        for (var i = 0; i < statements.Count; i++)
        {
            var span = statements[i];
            var (owner, offsets, start) = owners[i];
            var next = i + 1 < statements.Count ? statements[i + 1].EntryInstruction ?? statements[i + 1].InstructionStart : body.Instructions.Count;
            int? after = null;
            var reason = owner switch
            {
                null => _afterBrace,
                ReturnStatement or ThrowStatement or BreakStatement or ContinueStatement or GotoStatement or GotoCaseStatement or GotoDefaultStatement
                    or YieldBreakStatement or YieldReturnStatement => _afterJump,
                ExpressionStatement or VariableDeclarationStatement when !IsHeaderOf(owner, owner.Parent) => null,
                _ => _afterBlock
            };
            if (reason is null)
            {
                // Also a statement a switch jumps to, which takes no hook in front of it, can take one behind it.
                if (start is { } entry)
                {
                    after = exit.Find(entry, offsets, next, out reason);
                }
                else
                {
                    reason = _afterNoStart;
                }
            }

            result.Add(span with { AfterInstruction = after, NoAfterReason = reason });
        }

        return result.MoveToImmutable();
    }

    /// <summary>
    /// The declarations of the method's own locals in the printed tree: what names them in the text, and what they are in scope in.
    /// </summary>
    private static ImmutableArray<DecompiledLocal> Locals(EntityDeclaration declaration, ILFunction function, int localCount)
    {
        var locals = new HashSet<DecompiledLocal>();
        foreach (var node in declaration.Descendants)
        {
            var name = node switch
            {
                VariableInitializer variable => variable.Name,
                SingleVariableDesignation designation => designation.Identifier,
                CatchClause clause => clause.VariableName,
                _ => null
            };
            // The variables of a lambda or local function belong to its own function; its indexes count another body's locals.
            if (string.IsNullOrEmpty(name)
                || node.Annotation<ILVariableResolveResult>()?.Variable is not { Index: { } index } local
                || local.Function != function
                || !IsILLocal(local.Kind)
                || index >= localCount)
            {
                continue;
            }

            var (start, end, statement) = ScopeOf(node, declaration);
            locals.Add(new DecompiledLocal(index, name, start, end, statement));
        }

        return [.. locals.OrderBy(l => l.Index).ThenBy(l => l.ScopeStartLine)];
    }

    // The other kinds number something else: parameters, evaluation stack slots, or the handler of an exception that was never stored.
    private static bool IsILLocal(VariableKind kind) => kind is VariableKind.Local or VariableKind.PinnedLocal or VariableKind.PinnedRegionLocal
        or VariableKind.UsingLocal or VariableKind.ForeachLocal or VariableKind.ExceptionLocal or VariableKind.PatternLocal or VariableKind.DisplayClassLocal;

    /// <summary>
    /// The lines a declaration is in scope in, and the statement that limits it (null for the whole method). A declaration in the header of a loop, a <c>using</c> or
    /// a <c>catch</c> belongs to that statement; any other to the block around it.
    /// </summary>
    private static (int Start, int End, string? Statement) ScopeOf(AstNode node, EntityDeclaration declaration)
    {
        for (var current = node; current != declaration; current = current.Parent!)
        {
            var statement = current switch
            {
                ForStatement => "for",
                ForeachStatement => "foreach",
                UsingStatement => "using",
                FixedStatement => "fixed",
                CatchClause => "catch",
                SwitchStatement => "switch",
                _ => null
            };
            if (statement is not null)
            {
                return (current.StartLocation.Line, current.EndLocation.Line, statement);
            }

            if (current is BlockStatement block)
            {
                return ScopeOf(block, declaration);
            }
        }

        return (declaration.StartLocation.Line, declaration.EndLocation.Line, null);
    }

    private static (int Start, int End, string? Statement) ScopeOf(BlockStatement block, EntityDeclaration declaration)
    {
        var owner = block.Parent!;
        var (start, end) = (block.StartLocation.Line, block.EndLocation.Line);

        // The body of the method, or of the accessor that was asked for.
        if (owner == declaration || owner is Accessor)
        {
            return (start, end, null);
        }

        // "else" and "finally" stand on the line in front of their block.
        return owner switch
        {
            IfElseStatement branch when branch.TrueStatement == block => (branch.StartLocation.Line, end, "if"),
            IfElseStatement => (start - 1, end, "else"),
            TryCatchStatement attempt when attempt.TryBlock == block => (attempt.StartLocation.Line, end, "try"),
            TryCatchStatement => (start - 1, end, "finally"),
            ForStatement => (owner.StartLocation.Line, end, "for"),
            ForeachStatement => (owner.StartLocation.Line, end, "foreach"),
            WhileStatement => (owner.StartLocation.Line, end, "while"),
            DoWhileStatement => (owner.StartLocation.Line, end, "do"),
            UsingStatement => (owner.StartLocation.Line, end, "using"),
            LockStatement => (owner.StartLocation.Line, end, "lock"),
            FixedStatement => (owner.StartLocation.Line, end, "fixed"),
            CatchClause => (owner.StartLocation.Line, end, "catch"),
            SwitchSection => (owner.Parent!.StartLocation.Line, end, "switch"),
            _ => (start, end, "block")
        };
    }

    /// <summary>
    /// Why the sequence point of a loop's header line cannot stand for "before the loop"; null when it can or the point is no header. ILSpy gives the
    /// enumerator of a <c>foreach</c> a point of its own, on the collection; over an array it gives none, and the point on the whole statement is the
    /// load of an element. The point of a <c>while (true)</c> is the jump back.
    /// </summary>
    private static string? LoopHeaderReason(Statement? owner, DebugPoint point, DebugPoint[] points) => owner switch
    {
        ForeachStatement loop when StartsAt(point, loop) && !points.Any(p => StartsAt(p, loop.InExpression)) => _arrayLoop,
        WhileStatement { Condition: PrimitiveExpression { Value: true } } => _endlessLoop,
        _ => null
    };

    private static bool StartsAt(DebugPoint point, AstNode node) =>
        point.StartLine == node.StartLocation.Line && point.StartColumn == node.StartLocation.Column;

    /// <summary>
    /// Collects what the tree records on the code printed at a sequence point. Code of lambdas is left out: its offsets belong to another body.
    /// </summary>
    private static PrintedCode CodeAt(SyntaxTree tree, DebugPoint point, Statement? owner, string[] lines)
    {
        var offsets = new HashSet<int>();
        var hasInnerBranches = false;
        var isJump = owner is BreakStatement or ContinueStatement or GotoStatement or GotoCaseStatement or GotoDefaultStatement
            || lines[point.StartLine - 1].AsSpan(point.StartColumn - 1).StartsWith("}");
        var pending = new Stack<AstNode>();
        foreach (var top in tree.Children)
        {
            pending.Push(top);
        }

        while (pending.TryPop(out var node))
        {
            if (node.StartLocation.IsEmpty
                || IsAtOrBefore(node.EndLocation.Line, node.EndLocation.Column, point.StartLine, point.StartColumn)
                || IsAtOrBefore(point.EndLine, point.EndColumn, node.StartLocation.Line, node.StartLocation.Column))
            {
                continue;
            }

            if (node is Statement or Expression
                && IsAtOrBefore(point.StartLine, point.StartColumn, node.StartLocation.Line, node.StartLocation.Column)
                && IsAtOrBefore(node.EndLocation.Line, node.EndLocation.Column, point.EndLine, point.EndColumn))
            {
                foreach (var instruction in node.Annotations.OfType<ILInstruction>())
                {
                    AddOffsets(instruction, offsets);
                }

                hasInnerBranches |= node is ConditionalExpression or SwitchExpression
                    or UnaryOperatorExpression { Operator: UnaryOperatorType.NullConditional or UnaryOperatorType.NullConditionalRewrap }
                    or BinaryOperatorExpression { Operator: BinaryOperatorType.ConditionalAnd or BinaryOperatorType.ConditionalOr or BinaryOperatorType.NullCoalescing };
            }

            if (node is not (LambdaExpression or AnonymousMethodExpression))
            {
                foreach (var child in node.Children)
                {
                    pending.Push(child);
                }
            }
        }

        return new PrintedCode(offsets, hasInnerBranches, isJump);
    }

    private static void AddOffsets(ILInstruction instruction, HashSet<int> offsets)
    {
        foreach (var range in instruction.ILRanges)
        {
            for (var offset = range.Start; offset < range.End; offset++)
            {
                offsets.Add(offset);
            }
        }

        if (instruction is not ILFunction)
        {
            foreach (var child in instruction.Children)
            {
                AddOffsets(child, offsets);
            }
        }
    }

    /// <summary>
    /// The innermost statement a sequence point starts in; null when that is a block (the point is one of its braces).
    /// </summary>
    private static Statement? OwnerOf(SyntaxTree tree, DebugPoint point)
    {
        Statement? owner = null;
        AstNode? node = tree;
        while (node is not null)
        {
            if (node is Statement statement)
            {
                owner = statement;
            }

            node = node.Children.FirstOrDefault(c => !c.StartLocation.IsEmpty
                && IsAtOrBefore(c.StartLocation.Line, c.StartLocation.Column, point.StartLine, point.StartColumn)
                && !IsAtOrBefore(c.EndLocation.Line, c.EndLocation.Column, point.StartLine, point.StartColumn));
        }

        return owner is BlockStatement ? null : owner;
    }

    /// <summary>
    /// True for the statements inside the parentheses of a <c>using</c>, <c>fixed</c> or <c>for</c>: placing one places the statement it heads.
    /// </summary>
    private static bool IsHeaderOf(Statement statement, AstNode? parent) => parent switch
    {
        UsingStatement node => node.EmbeddedStatement != statement,
        FixedStatement node => node.EmbeddedStatement != statement,
        ForStatement node => node.EmbeddedStatement != statement,
        _ => false
    };

    private static bool IsAtOrBefore(int line, int column, int otherLine, int otherColumn) =>
        line < otherLine || (line == otherLine && column <= otherColumn);

    private static ImmutableArray<UnmappedStatement> Unmapped(SyntaxTree tree, EntityDeclaration? declaration, HashSet<Statement> placed, HashSet<Statement> rejected, string? wholeMethodReason)
    {
        var result = ImmutableArray.CreateBuilder<UnmappedStatement>();
        foreach (var statement in tree.Descendants.OfType<Statement>())
        {
            // Pure containers have no code of their own: what they hold is listed by itself.
            if (statement is BlockStatement or TryCatchStatement or CheckedStatement or UncheckedStatement or UnsafeStatement or LabelStatement or EmptyStatement
                || statement.StartLocation.IsEmpty
                || (statement.Parent is UsingStatement or FixedStatement && IsHeaderOf(statement, statement.Parent) && placed.Contains((Statement)statement.Parent))
                || placed.Contains(statement))
            {
                continue;
            }

            var reason = wholeMethodReason
                ?? ElsewhereReason(statement, declaration)
                ?? (rejected.Contains(statement) ? _badRange
                    : statement is VariableDeclarationStatement { Variables: var variables } && variables.All(v => v.Initializer is null) ? _declarationOnly
                    : _noInstructions);
            result.Add(new UnmappedStatement(statement.StartLocation.Line, statement.EndLocation.Line, reason));
        }

        return result.ToImmutable();
    }

    /// <summary>
    /// For a statement of a lambda or local function (or the declaration of one): which method its code was compiled into.
    /// </summary>
    private static string? ElsewhereReason(Statement statement, EntityDeclaration? declaration)
    {
        for (AstNode? node = statement; node is not null && node != declaration; node = node.Parent)
        {
            var kind = node switch
            {
                LambdaExpression or AnonymousMethodExpression => "a lambda",
                LocalFunctionDeclarationStatement => "a local function",
                _ => null
            };
            if (kind is null)
            {
                continue;
            }

            var home = node.Annotation<ILFunction>() is { } function ? function.MoveNextMethod ?? function.Method : null;

            return home is null
                ? $"This is the code of {kind}, which was compiled into another method."
                : $"This is the code of {kind}, which was compiled into another method: '{NameOf(home)}'.";
        }

        return null;
    }

    /// <summary>
    /// The name of a method with its type written the way Cecil and a hook write it (<c>Outer/Inner</c>).
    /// </summary>
    private static string NameOf(ICSharpCode.Decompiler.TypeSystem.IMethod method) =>
        $"{method.DeclaringTypeDefinition?.FullTypeName.ReflectionName.Replace('+', '/')}::{method.Name}";
}
