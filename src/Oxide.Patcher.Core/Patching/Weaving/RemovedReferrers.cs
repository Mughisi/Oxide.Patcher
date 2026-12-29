using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// The jumps to the instructions a Modify hook removed. A jump to the <c>k</c>-th removed instruction (<c>k</c> of 1 and more) is pointed at the
/// <c>k</c>-th inserted one, as the legacy tool's output did and existing hooks rely on.
/// <para>
/// A removal that cuts into a try block grows to the whole block (<see cref="ILWeaver.RemoveAfter"/>), where that numbering means nothing:
/// nothing is recorded and <see cref="Grown"/> tells the caller to fail the hook.
/// </para>
/// </summary>
internal sealed class RemovedReferrers
{
    private readonly List<Referrer> _referrers;

    private RemovedReferrers(List<Referrer> referrers, int removedCount = 0, bool grown = false)
    {
        _referrers = referrers;
        RemovedCount = removedCount;
        Grown = grown;
    }

    /// <summary>
    /// Gets how many jumps targeted a removed instruction other than the first.
    /// </summary>
    public int Count => _referrers.Count;

    /// <summary>
    /// Gets how many instructions were actually removed.
    /// </summary>
    public int RemovedCount { get; }

    /// <summary>
    /// Gets whether more instructions were removed than requested (the range cut into a try block); then no jump was recorded.
    /// </summary>
    public bool Grown { get; }

    /// <summary>
    /// Removes <paramref name="count"/> instructions at the weaver's pointer (<see cref="ILWeaver.RemoveAfter"/>) and records the jumps to the
    /// removed instructions that are not the first of them. The jumps to the first one are left to <see cref="ILWeaver.RemoveAfter"/>
    /// and <see cref="InjectionRedirect.RedirectBranches"/>, as in the legacy tool.
    /// </summary>
    /// <param name="weaver">The method's weaver, its pointer at the first instruction to remove.</param>
    /// <param name="count">How many instructions to remove.</param>
    /// <param name="referrers">The recorded jumps; empty when nothing was removed.</param>
    /// <returns>False, with nothing removed, when the weaver refuses the removal.</returns>
    public static bool TryRemove(ILWeaver weaver, int count, out RemovedReferrers referrers)
    {
        if (count <= 0)
        {
            referrers = new RemovedReferrers([]);

            return weaver.RemoveAfter(count);
        }

        var before = weaver.Instructions.ToArray();
        var targets = new List<(Instruction Jump, int Slot, Instruction Target)>();
        foreach (var instruction in before)
        {
            switch (instruction.Operand)
            {
                case Instruction target:
                    targets.Add((instruction, -1, target));
                    break;

                case Instruction[] table:
                    for (var i = 0; i < table.Length; i++)
                    {
                        targets.Add((instruction, i, table[i]));
                    }

                    break;
            }
        }

        if (!weaver.RemoveAfter(count))
        {
            referrers = new RemovedReferrers([]);

            return false;
        }

        // The removed instructions in the order they were in: the weaver's removal may have grown to a whole try block.
        var remaining = new HashSet<Instruction>(weaver.Instructions);
        var removedNumber = new Dictionary<Instruction, int>();
        foreach (var instruction in before)
        {
            if (!remaining.Contains(instruction))
            {
                removedNumber.Add(instruction, removedNumber.Count);
            }
        }

        if (removedNumber.Count != count)
        {
            referrers = new RemovedReferrers([], removedNumber.Count, grown: true);

            return true;
        }

        var recorded = new List<Referrer>();
        foreach (var (jump, slot, target) in targets)
        {
            if (remaining.Contains(jump) && removedNumber.TryGetValue(target, out var number) && number >= 1)
            {
                recorded.Add(new Referrer(jump, slot, number));
            }
        }

        referrers = new RemovedReferrers(recorded, removedNumber.Count);

        return true;
    }

    /// <summary>
    /// Points every recorded jump at the inserted instruction with the number of the removed instruction it targeted.
    /// </summary>
    /// <param name="inserted">The instructions the hook inserted, in order, already added to the weaver.</param>
    /// <returns>How many jumps have no inserted instruction of that number and were left as they are (at the instruction the weaver redirected them to).</returns>
    public int RetargetTo(IReadOnlyList<Instruction> inserted)
    {
        var left = 0;
        foreach (var (jump, slot, number) in _referrers)
        {
            if (number >= inserted.Count)
            {
                left++;
            }
            else if (slot < 0)
            {
                jump.Operand = inserted[number];
            }
            else
            {
                ((Instruction[])jump.Operand)[slot] = inserted[number];
            }
        }

        return left;
    }

    private readonly record struct Referrer(Instruction Jump, int Slot, int Number);
}
