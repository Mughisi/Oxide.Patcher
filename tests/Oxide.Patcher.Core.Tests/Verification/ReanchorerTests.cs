using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;
using static Oxide.Patcher.Verification.ReanchorFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The anchor-context fingerprint and re-anchoring over the synthetic game update corpus: each test compiles <c>Run</c> before and after an update and checks that
/// the proposal lands exactly on the <c>call Anchor()</c> of the new body.
/// </summary>
public sealed class ReanchorerTests
{
    private const string _before = "A(); B(); C(); Anchor(); D(); E(); F();";

    private static (SimpleHook Hook, int Expected, AnchorProposal[] Proposals) Reanchor(string oldRun, string newRun, int occurrence = 0)
    {
        var old = Method(Game(oldRun));
        var hook = HookAt(old, IndexOfCall(old, "Anchor"));
        var updated = Method(Game(newRun));

        return (hook, IndexOfCall(updated, "Anchor", occurrence), [.. new Reanchorer().Propose(hook, updated, TestContext.Current.CancellationToken)]);
    }

    [Fact]
    public void Propose_honours_a_cancelled_token()
    {
        var old = Method(Game(_before));
        var hook = HookAt(old, IndexOfCall(old, "Anchor"));

        Assert.Throws<OperationCanceledException>(() => new Reanchorer().Propose(hook, Method(Game(_before)), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Fingerprint_is_the_same_after_unrelated_instructions_are_added_elsewhere()
    {
        var old = Method(Game(_before));
        var updated = Method(Game("X(); Y(); X(); " + _before + " X(); Y(); Use(K());"));
        var oldIndex = IndexOfCall(old, "Anchor");
        var newIndex = IndexOfCall(updated, "Anchor");

        Assert.NotEqual(oldIndex, newIndex);
        Assert.Equal(ContextFingerprint.Compute(old, oldIndex), ContextFingerprint.Compute(updated, newIndex));
    }

    [Fact]
    public void Fingerprint_ignores_local_renumbering_branch_distance_and_short_or_long_branch_forms()
    {
        // The window holds a load of local k and the branch of the if; the update adds a local declared first (k becomes local 1) and so much code
        // inside the if that its branch needs the long form.
        var calls = string.Concat(Enumerable.Repeat("X(); Y(); ", 40));
        var old = Method(Game("int k = K(); Use(k); if (Flag) { Anchor(); A(); }"));
        var updated = Method(Game("int first = K(); Use(first); int k = K(); Use(k); if (Flag) { Anchor(); A(); " + calls + "}"));
        var oldIndex = IndexOfCall(old, "Anchor");
        var newIndex = IndexOfCall(updated, "Anchor");
        Assert.Contains(old.Body.Instructions.Take(oldIndex), i => i.OpCode.Code == Mono.Cecil.Cil.Code.Brfalse_S);
        Assert.Contains(updated.Body.Instructions.Take(newIndex), i => i.OpCode.Code == Mono.Cecil.Cil.Code.Brfalse);

        Assert.Equal(ContextFingerprint.Compute(old, oldIndex), ContextFingerprint.Compute(updated, newIndex));
    }

    [Fact]
    public void Fingerprint_changes_when_an_instruction_in_the_window_changes()
    {
        var old = Method(Game(_before));
        var updated = Method(Game("A(); B(); X(); Anchor(); D(); E(); F();"));

        Assert.NotEqual(ContextFingerprint.Compute(old, IndexOfCall(old, "Anchor")), ContextFingerprint.Compute(updated, IndexOfCall(updated, "Anchor")));
    }

    [Fact]
    public void Fingerprint_is_versioned_text_with_one_token_per_window_slot()
    {
        var old = Method(Game(_before));
        var fingerprint = ContextFingerprint.Compute(old, IndexOfCall(old, "Anchor"));

        Assert.StartsWith("ctx1;3;1;3;", fingerprint, StringComparison.Ordinal);
        var tokens = fingerprint.Split(';')[4..];
        Assert.Equal(7, tokens.Length);
        Assert.StartsWith("call:", tokens[3], StringComparison.Ordinal); // the anchor
        Assert.True(ContextFingerprint.IsReadable(fingerprint));
        Assert.False(ContextFingerprint.IsReadable(null));
        Assert.False(ContextFingerprint.IsReadable("ctx9;3;1;3;nop"));
        Assert.False(ContextFingerprint.IsReadable("ctx1;3;1;3;nop"));
        Assert.Equal(fingerprint, ContextFingerprint.Compute(old, IndexOfCall(old, "Anchor")));
    }

    [Fact]
    public void Fingerprint_at_the_edges_of_the_body_marks_the_missing_slots()
    {
        var old = Method(Game(_before));
        var first = ContextFingerprint.Compute(old, 0).Split(';')[4..];
        var last = ContextFingerprint.Compute(old, old.Body.Instructions.Count - 1).Split(';')[4..];

        Assert.Equal(["^", "^", "^"], first[..3]);
        Assert.Equal(["$", "$", "$"], last[4..]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ContextFingerprint.Compute(old, old.Body.Instructions.Count));
        Assert.Throws<ArgumentOutOfRangeException>(() => ContextFingerprint.Compute(old, -1));
    }

    [Fact]
    public void Reanchor_finds_the_new_index_when_a_line_was_added_above()
    {
        var (hook, expected, proposals) = Reanchor(_before, "X(); " + _before);

        Assert.Equal(hook.InjectionIndex + 2, expected); // call X() and its nop
        var top = proposals[0];
        Assert.Equal(expected, top.InjectionIndex);
        Assert.True(top.Confidence >= 0.9);
        Assert.Equal(1.0, top.Confidence); // an identical window at one position
        Assert.Equal(1, top.EqualMatches);
        Assert.All(proposals.Skip(1), p => Assert.True(p.Confidence < 1.0));
    }

    [Fact]
    public void Reanchor_keeps_the_index_when_lines_are_added_after_the_window()
    {
        var (hook, expected, proposals) = Reanchor(_before, _before + " X(); Y();");

        Assert.Equal(hook.InjectionIndex, expected);
        Assert.Equal(expected, proposals[0].InjectionIndex);
        Assert.Equal(1.0, proposals[0].Confidence);
    }

    [Fact]
    public void Reanchor_finds_the_anchor_when_statements_were_added_around_it()
    {
        var (_, expected, proposals) = Reanchor(_before, "A(); B(); C(); X(); Anchor(); Y(); D(); E(); F();");

        Assert.Equal(expected, proposals[0].InjectionIndex);
        Assert.InRange(proposals[0].Confidence, 0.6, 0.9);
    }

    [Fact]
    public void Reanchor_finds_the_anchor_after_a_reordered_call()
    {
        var (hook, expected, proposals) = Reanchor(_before, "A(); C(); B(); Anchor(); D(); E(); F();");

        Assert.Equal(hook.InjectionIndex, expected);
        Assert.Equal(expected, proposals[0].InjectionIndex);
        Assert.InRange(proposals[0].Confidence, 0.6, 0.999);
    }

    [Fact]
    public void Reanchor_finds_the_anchor_after_a_constant_was_inlined()
    {
        // int k = 5 ... Use(k) becomes Use(5): the store and the load of the local disappear, so the anchor moves up by two.
        var (hook, expected, proposals) = Reanchor("int k = 5; A(); Use(k); Anchor(); D(); E(); F();", "A(); Use(5); Anchor(); D(); E(); F();");

        Assert.Equal(hook.InjectionIndex - 2, expected);
        Assert.Equal(expected, proposals[0].InjectionIndex);
        Assert.InRange(proposals[0].Confidence, 0.6, 0.999);
    }

    [Fact]
    public void Reanchor_returns_low_confidence_when_the_window_changed()
    {
        var (_, expected, proposals) = Reanchor(_before, "A(); B(); X(); Anchor(); Y(); E(); F();");

        Assert.Equal(expected, proposals[0].InjectionIndex);
        Assert.True(proposals[0].Confidence < 0.9, $"confidence {proposals[0].Confidence}");
        Assert.True(proposals[0].Confidence > 0);
    }

    [Fact]
    public void Reanchor_returns_several_ranked_proposals_when_the_window_repeats()
    {
        var (hook, first, proposals) = Reanchor(_before, _before + " " + _before);
        var second = IndexOfCall(Method(Game(_before + " " + _before)), "Anchor", 1);

        Assert.Equal(hook.InjectionIndex, first);
        Assert.Equal([first, second], proposals.Take(2).Select(p => p.InjectionIndex));
        Assert.All(proposals.Take(2), p =>
        {
            Assert.Equal(1.0, p.Match);
            Assert.Equal(2, p.EqualMatches);
            Assert.True(p.Confidence < 1.0);
            Assert.Contains("2 positions", p.Reason, StringComparison.Ordinal);
        });
        Assert.Equal(proposals[0].Confidence, proposals[1].Confidence);
    }

    [Fact]
    public void Reanchor_proposes_nothing_when_the_anchor_and_its_context_are_gone()
    {
        var (_, _, proposals) = Reanchor(_before, "X(); Y(); Anchor();");
        var old = Method(Game(_before));

        var gone = new Reanchorer().Propose(HookAt(old, IndexOfCall(old, "Anchor")), Method(Game("X(); Y();")), TestContext.Current.CancellationToken);

        Assert.Empty(gone);
        Assert.NotEmpty(proposals); // the anchor alone, with none of its context, is still worth a (low) proposal
        Assert.True(proposals[0].Confidence < 0.9);
    }

    [Fact]
    public void Reanchor_never_proposes_an_index_outside_the_body()
    {
        var old = Method(Game(_before));
        var atEnd = HookAt(old, old.Body.Instructions.Count - 1); // the ret
        var shorter = Method(Game("A();"));
        var modify = Modify(Assembly, "Game", Signature("Run"), "Removes", IndexOfCall(old, "F"), []) with
        {
            RemoveCount = 2,
            ContextFingerprint = ContextFingerprint.Compute(AnchorBody.Of(old), IndexOfCall(old, "F"), 2),
        };

        var atEndProposals = new Reanchorer().Propose(atEnd, shorter, TestContext.Current.CancellationToken);
        var modifyProposals = new Reanchorer().Propose(modify, Method(Game("A(); F();")), TestContext.Current.CancellationToken);

        Assert.NotEmpty(atEndProposals);
        Assert.All(atEndProposals, p => Assert.InRange(p.InjectionIndex, 0, shorter.Body.Instructions.Count - 1));
        Assert.All(modifyProposals, p => Assert.True(p.InjectionIndex + 2 < Method(Game("A(); F();")).Body.Instructions.Count));
    }

    [Fact]
    public void A_Modify_hook_counts_the_instructions_it_removes_as_part_of_its_anchor()
    {
        // The update changes the instruction right after the anchor: for a Simple hook it is context, for a Modify hook that removes it, it is the anchor.
        var old = Method(Game(_before));
        var index = IndexOfCall(old, "Anchor");
        var updated = Method(Game("A(); B(); C(); Anchor(); X(); E(); F();"));
        var simple = HookAt(old, index);
        var modify = Modify(Assembly, "Game", Signature("Run"), "Removes", index, []) with
        {
            RemoveCount = 3,
            ContextFingerprint = ContextFingerprint.Compute(AnchorBody.Of(old), index, 3),
        };

        var simpleTop = new Reanchorer().Propose(simple, updated, TestContext.Current.CancellationToken)[0];
        var modifyTop = new Reanchorer().Propose(modify, updated, TestContext.Current.CancellationToken)[0];

        Assert.Equal(index, simpleTop.InjectionIndex);
        Assert.Equal(index, modifyTop.InjectionIndex);
        Assert.True(modifyTop.Confidence < simpleTop.Confidence, $"modify {modifyTop.Confidence}, simple {simpleTop.Confidence}");
        Assert.StartsWith("ctx1;3;3;3;", modify.ContextFingerprint, StringComparison.Ordinal);
    }

    [Fact]
    public void Reanchor_proposes_nothing_without_a_readable_fingerprint()
    {
        var old = Method(Game(_before));
        var hook = HookAt(old, IndexOfCall(old, "Anchor"));

        Assert.Empty(new Reanchorer().Propose(hook with { ContextFingerprint = null }, old, TestContext.Current.CancellationToken));
        Assert.Empty(new Reanchorer().Propose(hook with { ContextFingerprint = "not a fingerprint" }, old, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Proposals_are_deterministic_and_ranked_by_match_then_distance()
    {
        var (_, _, first) = Reanchor(_before, "X(); " + _before + " " + _before);
        var (_, _, second) = Reanchor(_before, "X(); " + _before + " " + _before);

        Assert.Equal(first, second);
        Assert.True(first.Length <= 5);
        for (var i = 1; i < first.Length; i++)
        {
            Assert.True(first[i - 1].Match >= first[i].Match);
        }
    }

    [Fact]
    public void Confidence_is_one_only_for_a_full_match_at_one_position()
    {
        Assert.Equal(1.0, AnchorScoring.Confidence(1.0, 1));
        Assert.True(AnchorScoring.Confidence(1.0, 2) < 1.0);
        Assert.True(AnchorScoring.Confidence(0.95, 1) < 1.0);
        Assert.Equal(0.0, AnchorScoring.Confidence(0.0, 1));
    }
}
