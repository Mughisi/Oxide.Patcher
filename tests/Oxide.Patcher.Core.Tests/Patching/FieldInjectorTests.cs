using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The new-field injector against the legacy algorithm (<c>Patcher.InjectCustomFields</c> in <c>legacy/src/Patching/Patcher.cs</c>).
/// </summary>
public sealed class FieldInjectorTests
{
    private const string _source = """
        public class Holder
        {
            public int Existing;
            public class Inner { }
        }

        public class Other { }
        """;

    private static FieldResult Inject(ModifierFixture fixture, Oxide.Patcher.Models.NewField field, bool withOxideCore = true) =>
        new FieldInjector().Inject(field, fixture.Assembly, withOxideCore ? fixture.OxideCore : null, fixture.Diagnostics);

    [Fact]
    public void Injected_fields_are_public_and_NotSerialized()
    {
        var fixture = ModifierFixture.Create(_source);

        var core = Inject(fixture, ModifierFixture.Field("Holder", "Interface", "Oxide.Core|Oxide.Core.Interface"));
        var number = Inject(fixture, ModifierFixture.Field("Holder", "Number", "System.Runtime|System.Int32"));

        Assert.Equal(HookOutcome.Applied, core.Outcome);
        Assert.Equal(HookOutcome.Applied, number.Outcome);
        var holder = fixture.Type("Holder");
        var added = holder.Fields.Single(f => f.Name == "Interface");
        Assert.Equal(FieldAttributes.Public | FieldAttributes.NotSerialized, added.Attributes);
        Assert.Equal("Oxide.Core.Interface", added.FieldType.FullName);
        Assert.Equal("Oxide.Core", added.FieldType.Scope.Name);
        var integer = holder.Fields.Single(f => f.Name == "Number");
        Assert.Equal(FieldAttributes.Public | FieldAttributes.NotSerialized, integer.Attributes);
        Assert.Equal("System.Int32", integer.FieldType.FullName);
        Assert.Empty(fixture.Diagnostics.Items);
    }

    [Fact]
    public void A_field_can_be_added_to_a_nested_type()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Inject(fixture, ModifierFixture.Field("Holder/Inner", "Number", "System.Runtime|System.Int32"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Single(fixture.Type("Holder/Inner").Fields, f => f.Name == "Number");
    }

    [Fact]
    public void A_generic_field_type_is_written_with_its_arguments_in_brackets()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Inject(fixture, ModifierFixture.Field("Holder", "Items", "System.Runtime|System.Collections.Generic.IEnumerable[System.Runtime|System.Int32]"));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var field = fixture.Type("Holder").Fields.Single(f => f.Name == "Items");
        var generic = Assert.IsType<GenericInstanceType>(field.FieldType);
        Assert.Equal("System.Collections.Generic.IEnumerable`1", generic.ElementType.FullName);
        Assert.Equal("System.Int32", Assert.Single(generic.GenericArguments).FullName);
    }

    [Fact]
    public void Injecting_the_same_field_twice_reports_it_and_leaves_one_field()
    {
        var fixture = ModifierFixture.Create(_source);
        var field = ModifierFixture.Field("Holder", "Number", "System.Runtime|System.Int32");

        var first = Inject(fixture, field);
        var second = Inject(fixture, field);

        Assert.Equal(HookOutcome.Applied, first.Outcome);
        Assert.Equal(HookOutcome.Skipped, second.Outcome);
        Assert.Single(fixture.Type("Holder").Fields, f => f.Name == "Number");
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FieldAlreadyExists && d.Severity == Severity.Warning);
    }

    [Fact]
    public void A_field_that_exists_with_another_type_returns_Failed_and_keeps_the_existing_field()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Inject(fixture, ModifierFixture.Field("Holder", "Existing", "Oxide.Core|Oxide.Core.Interface"));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal("System.Int32", Assert.Single(fixture.Type("Holder").Fields, f => f.Name == "Existing").FieldType.FullName);
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FieldAlreadyExists && d.Severity == Severity.Error);
    }

    [Fact]
    public void A_flagged_field_is_Skipped_with_a_warning()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Inject(fixture, ModifierFixture.Field("Holder", "Number", "System.Runtime|System.Int32", flagged: true));

        Assert.Equal(HookOutcome.Skipped, result.Outcome);
        Assert.DoesNotContain(fixture.Type("Holder").Fields, f => f.Name == "Number");
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FlaggedItemIgnored && d.Severity == Severity.Warning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("System.Int32")]
    [InlineData("NoSuchAssembly|System.Int32")]
    [InlineData("System.Runtime|No.Such.Type")]
    [InlineData("System.Runtime|System.Collections.Generic.IEnumerable[NoSuchAssembly|System.Int32]")]
    public void A_field_type_that_cannot_be_found_returns_Failed(string fieldType)
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Inject(fixture, ModifierFixture.Field("Holder", "Number", fieldType));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.Reason));
        Assert.DoesNotContain(fixture.Type("Holder").Fields, f => f.Name == "Number");
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FieldTypeUnresolved && d.Severity == Severity.Error);
    }

    [Fact]
    public void A_missing_target_type_returns_Failed_and_the_next_field_is_still_added()
    {
        var fixture = ModifierFixture.Create(_source);

        var missing = Inject(fixture, ModifierFixture.Field("NoSuchType", "Number", "System.Runtime|System.Int32"));
        var next = Inject(fixture, ModifierFixture.Field("Other", "Number", "System.Runtime|System.Int32"));

        Assert.Equal(HookOutcome.Failed, missing.Outcome);
        Assert.Equal(HookOutcome.Applied, next.Outcome);
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FieldTargetTypeMissing && d.Severity == Severity.Error);
        Assert.Single(fixture.Type("Other").Fields, f => f.Name == "Number");
    }

    [Fact]
    public void Oxide_Core_may_be_absent_when_no_field_type_needs_it()
    {
        var fixture = ModifierFixture.Create(_source);

        // No Oxide.Core module is given, as when the project has none.
        var plain = Inject(fixture, ModifierFixture.Field("Holder", "Number", "System.Runtime|System.Int32"), withOxideCore: false);

        Assert.Equal(HookOutcome.Applied, plain.Outcome);
    }
}
