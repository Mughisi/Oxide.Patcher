using System.Collections.Immutable;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Finds the places inside an expression that chooses between values (<c>a ? b : c</c>, <c>a ?? b</c>, <c>a &amp;&amp; b</c>) where the evaluation stack is
/// empty, so that they look like the start of a statement.
/// </summary>
/// <remarks>
/// The ways through such an expression meet with its value on the stack. A place is inside it when it leads to that meeting point, and a jump in front of
/// the place leads there by a way of its own. Ways that already met with an empty stack, such as those behind an <c>if</c>, belong to earlier statements.
/// </remarks>
/// <param name="instructions">The instructions of the method.</param>
/// <param name="positions">Their positions.</param>
/// <param name="depths">How many values are on the stack before each of them.</param>
internal sealed class ChoiceParts(List<Instruction> instructions, Dictionary<Instruction, int> positions, ImmutableArray<int> depths)
{
    private HashSet<int>? _meetings;

    /// <summary>
    /// The places a jump leads to with a value on the stack.
    /// </summary>
    private HashSet<int> AllMeetings => _meetings ??= [.. Enumerable.Range(0, instructions.Count).SelectMany(Targets).Where(target => depths[target] > 0)];

    /// <summary>
    /// Whether a place with an empty stack is inside such an expression. The start of the expression is not.
    /// </summary>
    /// <param name="position">The position of an instruction.</param>
    public bool Contains(int position)
    {
        var (visited, meetings) = Follow(position);
        if (meetings.Count == 0)
        {
            return false;
        }

        foreach (var other in Enumerable.Range(0, position).SelectMany(Targets).Where(target => target > position).ToHashSet())
        {
            var shared = depths[other] > 0 ? [other] : Follow(other).Meetings;
            shared.IntersectWith(meetings);
            if (shared.Any(meeting => meeting == other || !visited.Any(place => place != meeting && place != position && Separates(place, position, other, meeting))))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether both ways to a meeting point pass a place.
    /// </summary>
    private bool Separates(int place, int one, int other, int meeting) =>
        !Follow(one, place).Meetings.Contains(meeting) && (other == place || !Follow(other, place).Meetings.Contains(meeting));

    /// <summary>
    /// Follows every way forward from a place until a statement is complete.
    /// </summary>
    /// <param name="from">The place.</param>
    /// <param name="without">A place no way may pass.</param>
    /// <returns>The places on the ways, and the meeting points among them.</returns>
    private (HashSet<int> Visited, HashSet<int> Meetings) Follow(int from, int without = -1)
    {
        var visited = new HashSet<int>();
        var meetings = new HashSet<int>();
        var pending = new Stack<int>([from]);
        while (pending.TryPop(out var at))
        {
            if (at == without || at >= instructions.Count || !visited.Add(at))
            {
                continue;
            }

            if (AllMeetings.Contains(at))
            {
                meetings.Add(at);
            }

            foreach (var target in Targets(at).Where(target => target > at))
            {
                pending.Push(target);
            }

            // What takes the last value and is no jump completes a statement.
            var flow = instructions[at].OpCode.FlowControl;
            var completes = flow is not FlowControl.Cond_Branch && depths[at] > 0 && at + 1 < depths.Length && depths[at + 1] == 0;
            if (!completes && flow is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw))
            {
                pending.Push(at + 1);
            }
        }

        return (visited, meetings);
    }

    private IEnumerable<int> Targets(int position)
    {
        Instruction[] targets = instructions[position].Operand switch
        {
            Instruction target => [target],
            Instruction[] table => table,
            _ => []
        };

        return targets.Where(positions.ContainsKey).Select(target => positions[target]);
    }
}
