using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Tests.Importing;

/// <summary>
/// A patched game that can be run.
/// </summary>
/// <param name="Method">The patched method, its body as written.</param>
/// <param name="Image">The bytes of the game.</param>
/// <param name="OxideCore">The bytes of the Oxide.Core it calls.</param>
internal sealed record WovenGame(MethodDefinition Method, byte[] Image, byte[] OxideCore)
{
    /// <summary>
    /// Has the runtime compile the patched method without running it; it throws when the method is not valid.
    /// </summary>
    public void Prepare()
    {
        var context = new AssemblyLoadContext("prepared game", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(OxideCore));
            var type = context.LoadFromStream(new MemoryStream(Image)).GetType(Method.DeclaringType.FullName.Replace('/', '+'), throwOnError: true)!;
            var method = type.GetMethod(Method.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// Runs the patched method in a fresh copy of the game, on a new object when it is an instance method.
    /// </summary>
    /// <param name="arguments">The arguments; those passed by reference are changed in place.</param>
    /// <returns>What it logged, each entry followed by a semicolon, then how it ended: <c>=value</c>, the name of an exception, or nothing.</returns>
    public string Run(params object?[] arguments)
    {
        var context = new AssemblyLoadContext("woven game", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(OxideCore));
            var game = context.LoadFromStream(new MemoryStream(Image));
            var type = game.GetType(Method.DeclaringType.FullName.Replace('/', '+'), throwOnError: true)!;
            var method = type.GetMethod(Method.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!;
            string end;
            try
            {
                var result = method.Invoke(method.IsStatic ? null : Activator.CreateInstance(type), arguments);
                end = method.ReturnType == typeof(void) ? "" : "=" + result;
            }
            catch (TargetInvocationException ex)
            {
                end = ex.InnerException!.GetType().Name;
            }

            return (string)game.GetType("Game.Log", throwOnError: true)!.GetField("Text")!.GetValue(null)! + end;
        }
        finally
        {
            context.Unload();
        }
    }
}
