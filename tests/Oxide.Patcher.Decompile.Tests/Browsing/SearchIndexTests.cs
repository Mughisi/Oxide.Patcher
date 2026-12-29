using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests.Browsing;

public class SearchIndexTests
{
    private static readonly SearchIndex.Type _player = TypeOf("Demo.Player", "Player");
    private static readonly SearchIndex.Type _playerModel = TypeOf("Demo.PlayerModel", "PlayerModel");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SearchIndex.Type TypeOf(string fullName, string name) => new("Game.dll", fullName, name, fullName.Replace('/', '.'));

    private static SearchIndex Members(params string[] names)
    {
        var index = new SearchIndex();
        foreach (var name in names)
        {
            index.AddMember(_player, MemberKind.Method, name, name + "()", null);
        }

        return index;
    }

    private static string[] Displays(SearchIndex index, string query, int limit = 50) =>
        [.. index.Search(query, limit, Token).Select(r => r.Display)];

    [Fact]
    public void Exact_comes_before_prefix_before_word_start_before_substring()
    {
        var index = Members("Churt", "OnHurt", "HurtBox", "Hurt", "Heal");

        Assert.Equal(["Hurt()", "HurtBox()", "OnHurt()", "Churt()"], Displays(index, "hurt"));
        var scores = index.Search("hurt", 50, Token).Select(r => r.Score).ToList();
        Assert.Equal(scores.OrderDescending(), scores);
        Assert.Equal(4, scores.Distinct().Count());
    }

    [Theory]
    [InlineData("On_hurt")]
    [InlineData("OnHurt")]
    [InlineData("HTTPHurt")]
    [InlineData("Level2Hurt")]
    [InlineData("IThing.Hurt")]
    public void A_word_inside_a_name_beats_a_plain_substring(string name)
    {
        var index = Members("Xhurt", name);

        Assert.Equal([name + "()", "Xhurt()"], Displays(index, "hurt"));
    }

    [Fact]
    public void A_later_word_start_counts_when_an_earlier_occurrence_is_inside_a_word()
    {
        var index = Members("Achurtzzzzzzzz", "ChurtOnHurt");

        Assert.Equal(["ChurtOnHurt()", "Achurtzzzzzzzz()"], Displays(index, "hurt"));
    }

    [Fact]
    public void Ties_go_to_the_shorter_display_and_then_ordinally()
    {
        var index = new SearchIndex();
        index.AddMember(_player, MemberKind.Method, "Hurt", "void Hurt(int amount)", null);
        index.AddMember(_player, MemberKind.Method, "Hurt", "void Hurt(b)", null);
        index.AddMember(_player, MemberKind.Method, "Hurt", "void Hurt(a)", null);

        Assert.Equal(["void Hurt(a)", "void Hurt(b)", "void Hurt(int amount)"], Displays(index, "Hurt"));
    }

    [Fact]
    public void Equal_displays_are_ordered_by_type()
    {
        var index = new SearchIndex();
        index.AddMember(_playerModel, MemberKind.Method, "Update", "void Update()", null);
        index.AddMember(_player, MemberKind.Method, "Update", "void Update()", null);

        Assert.Equal(["Demo.Player", "Demo.PlayerModel"], index.Search("Update", 10, Token).Select(r => r.TypeFullName));
    }

    [Fact]
    public void The_limit_keeps_the_best_results_in_order()
    {
        var index = Members("aHurt", "HurtTwo", "Hurt", "xhurt", "HurtOne", "OnHurt");

        Assert.Equal(["Hurt()", "HurtOne()", "HurtTwo()"], Displays(index, "hurt", 3));
        Assert.Empty(Displays(index, "hurt", 0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Player::")]
    [InlineData("::")]
    [InlineData("Player.")]
    public void A_query_without_a_name_finds_nothing(string query)
    {
        Assert.Empty(Displays(Members("Hurt"), query));
    }

    [Theory]
    [InlineData("Player::Hurt")]
    [InlineData("player.hurt")]
    [InlineData(" Player :: Hurt ")]
    public void The_type_member_form_matches_members_of_matching_types_with_the_exact_type_first(string query)
    {
        var other = TypeOf("Demo.Animal", "Animal");
        var index = new SearchIndex();
        index.AddMember(_playerModel, MemberKind.Method, "Hurt", "in model", null);
        index.AddMember(_player, MemberKind.Method, "Hurt", "in player, long line", null);
        index.AddMember(other, MemberKind.Method, "Hurt", "in animal", null);
        index.AddType(_player, null, "class Player");

        Assert.Equal(["in player, long line", "in model"], Displays(index, query));
    }

    [Fact]
    public void A_better_member_name_beats_a_better_type_name()
    {
        var index = new SearchIndex();
        index.AddMember(_player, MemberKind.Method, "HurtMore", "in player", null);
        index.AddMember(_playerModel, MemberKind.Method, "Hurt", "in model", null);

        Assert.Equal(["in model", "in player"], Displays(index, "Player::Hurt"));
    }

    [Fact]
    public void A_qualified_type_part_matches_the_end_of_the_full_name()
    {
        var inner = TypeOf("Demo.Outer/Inner", "Inner");
        var other = TypeOf("Other.Inner", "Inner");
        var index = new SearchIndex();
        index.AddMember(inner, MemberKind.Method, "Deep", "in outer", null);
        index.AddMember(other, MemberKind.Method, "Deep", "in other", null);

        Assert.Equal(["in outer"], Displays(index, "Outer.Inner::Deep"));
        Assert.Equal(["in outer"], Displays(index, "Outer/Inner::Deep"));
        Assert.Equal(["in outer"], Displays(index, "Demo.Outer.Inner.Deep"));
    }

    [Fact]
    public void Constructors_are_found_with_either_separator()
    {
        var index = Members(".ctor", "Ctor");

        Assert.Equal([".ctor()"], Displays(index, "Player::.ctor"));
        Assert.Equal([".ctor()"], Displays(index, "Player..ctor"));
        Assert.Equal([".ctor()"], Displays(index, ".ctor"));
    }

    [Fact]
    public void Generic_arguments_and_arity_in_a_query_are_ignored()
    {
        var box = TypeOf("Demo.Box`1", "Box");
        var index = new SearchIndex();
        index.AddMember(box, MemberKind.Method, "Get", "T Get()", null);

        Assert.Equal(["T Get()"], Displays(index, "Box<T>::Get"));
        Assert.Equal(["T Get()"], Displays(index, "Box`1.Get<int>"));
    }

    [Fact]
    public void A_nested_type_is_a_member_of_its_type_and_a_type_matches_a_plain_word()
    {
        var outer = TypeOf("Demo.Outer", "Outer");
        var inner = TypeOf("Demo.Outer/Inner", "Inner");
        var index = new SearchIndex();
        index.AddType(outer, null, "class Outer");
        index.AddType(inner, outer, "class Inner");

        var nested = Assert.Single(index.Search("Outer.Inner", 10, Token));

        Assert.Equal((MemberKind.NestedType, "Demo.Outer/Inner", "class Inner"), (nested.Kind, nested.TypeFullName, nested.Display));
        Assert.Equal(["class Outer"], Displays(index, "outer"));
        Assert.Equal(["class Inner"], Displays(index, "inner"));
    }

    [Fact]
    public void A_cancelled_token_stops_the_search()
    {
        var index = Members("Hurt");

        Assert.Throws<OperationCanceledException>(() => index.Search("Hurt", 10, new CancellationToken(canceled: true)));
    }
}
