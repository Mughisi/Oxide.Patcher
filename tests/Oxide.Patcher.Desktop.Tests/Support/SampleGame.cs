using Oxide.Patcher.Models;

namespace Oxide.Patcher.Desktop.Tests.Support
{
    /// <summary>
    /// A game folder with a compiled game: this test assembly, copied under the name of the game's assembly. For the tests that decompile for real.
    /// </summary>
    internal static class SampleGame
    {
        private const string _type = "SampleGameCode.BasePlayer";

        private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

        /// <summary>
        /// A Simple and a Modify hook on <c>BasePlayer.Hurt</c>, and a third hook on it; all count original instructions.
        /// </summary>
        public static Project Create(string gameFolder)
        {
            File.Copy(typeof(SampleGame).Assembly.Location, Path.Combine(gameFolder, EditorProjects.Main), overwrite: true);

            return new Project("Rust (Oxide)", gameFolder, null,
            [
                new Layer("main", LayerRole.Custom, false, "build-1",
                [
                    new Manifest(
                        EditorProjects.Main,
                        [
                            EditorProjects.Simple("OnPlayerHurt", EditorProjects.Main, _type, _hurt, category: "Player") with { InjectionIndex = 0, IndexBase = IndexBase.Original },
                            EditorProjects.Modify("OnPlayerHurt [patch]", EditorProjects.Main, _type, "Player") with { Signature = _hurt, InjectionIndex = 0, IndexBase = IndexBase.Original },
                            EditorProjects.Simple("OnPlayerHurtStart", EditorProjects.Main, _type, _hurt, category: "Player") with { InjectionIndex = 0, IndexBase = IndexBase.Original },
                        ],
                        [],
                        []),
                ]),
            ]);
        }
    }
}

namespace SampleGameCode
{
    /// <summary>
    /// Compiled into this assembly only to be decompiled; nothing calls it.
    /// </summary>
    public class BasePlayer
    {
        private readonly List<string> _log = [];
        private float _health = 100f;
        private float _armour = 0.25f;
        private bool _isDead;

        /// <summary>
        /// Takes damage.
        /// </summary>
        /// <param name="amount">How much.</param>
        /// <param name="reason">Why.</param>
        public void Hurt(float amount, string reason)
        {
            if (_isDead || amount <= 0f)
            {
                return;
            }

            // Armour takes its share first.
            var damage = amount * (1f - _armour);
            _armour = Math.Max(0f, _armour - 0.01f);
            _health -= damage;
            for (var i = 0; i < _log.Count; i++)
            {
                if (_log[i] == reason)
                {
                    _log.RemoveAt(i);
                }
            }

            _log.Add(reason);
            if (_health <= 0f)
            {
                _health = 0f;
                Die(reason);
            }
        }

        private void Die(string reason)
        {
            _isDead = true;
            _log.Add("Died: " + reason);
        }
    }
}
