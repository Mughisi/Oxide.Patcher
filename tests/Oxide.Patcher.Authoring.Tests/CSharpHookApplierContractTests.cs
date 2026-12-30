using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;

namespace Oxide.Patcher.Authoring.Tests;

public sealed class CSharpHookApplierContractTests : HookApplierContract
{
    private static readonly MethodSignature _signature = new(MethodExposure.Public, "System.Void", "Iv", []);

    protected override IHookApplier CreateApplier() => new CSharpHookApplier();

    protected override HookDefinition CreateHook(int injectionIndex) =>
        new CSharpHook(HookId.From("Harness.dll", "C", _signature, "OnTest"), "OnTest", "OnTest", null, null, "Harness.dll", "C", _signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = injectionIndex,
            Source = ["Oxide.Core.Interface.CallHook(\"OnTest\");"],
        };

    protected override HookDefinition CreateHookOfAnotherKind() => HookHarness.Simple(hookName: "Other");
}
