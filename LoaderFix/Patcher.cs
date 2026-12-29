using System;
using System.Linq;
using System.Reflection;
using BepInEx.Preloader.Core.Patching;
using Il2CppInterop.Runtime;
namespace SprocketTogether.LoaderFix
{
    /// <summary>
    /// Il2CppInterop looks up Class::GetDefaultFieldValue with a list of byte patterns and takes the first hit.
    /// In Sprocket (Unity 6000.3.21) an older, generic pattern hits an unrelated function before the right one is tried,
    /// which crashes the game (BepInEx/Il2CppInterop issue #284). This moves the Unity 6000.3 pattern to the front.
    /// </summary>
    [PatcherPluginInfo("sprockettogether.loaderfix", "SprocketTogether Loader Fix", "0.1.0")]
    public class Patcher : BasePatcher
    {
        private const string HookType = "Il2CppInterop.Runtime.Injection.Hooks.Class_GetFieldDefaultValue_Hook";
        private const string Wanted = "\x48\x89\x5C\x24\x08\x57\x48\x81\xEC";
        public override void Initialize()
        {
            try
            {
                var hook = typeof(IL2CPP).Assembly.GetType(HookType, true);
                var field = hook.GetField("s_Signatures", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                var list = (Array)field.GetValue(null);
                var pattern = list.GetType().GetElementType()
                    .GetField("pattern", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                var items = list.Cast<object>().ToArray();
                int hit = Array.FindIndex(items, i => ((string)pattern.GetValue(i)).StartsWith(Wanted, StringComparison.Ordinal));
                if (hit < 0)
                {
                    Log.LogWarning("Unity 6000.3 signature not found, leaving the list unchanged");
                    return;
                }
                var sorted = new[] { items[hit] }.Concat(items.Where((_, i) => i != hit)).ToArray();
                for (int i = 0; i < sorted.Length; i++)
                    list.SetValue(sorted[i], i);
                Log.LogInfo($"Moved Unity 6000.3 signature from position {hit} to 0");
            }
            catch (Exception e)
            {
                Log.LogError("Loader fix failed: " + e);
            }
        }
    }
}
