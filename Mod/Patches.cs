using System;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Sprocket;
using Sprocket.ArtificialIntelligence;
using Sprocket.DamageModelling;
using Sprocket.SceneManagement;
using Sprocket.VehicleControl;
using Sprocket.Vehicles;
using SprocketTogether.Core;
using UnityEngine.Events;
using ITask = Il2CppSystem.Threading.Tasks.Task;
namespace SprocketTogether
{
    /// <summary>
    /// All hooks into the game. Each one is applied on its own, so a game update that breaks one is reported by name.
    /// </summary>
    public static class Patches
    {
        public static int Failed;
        public static void Apply(Harmony h)
        {
            void P(Type t, string name, string prefix, string postfix, params Type[] args)
            {
                try
                {
                    var m = args.Length > 0 ? AccessTools.Method(t, name, args) : AccessTools.Method(t, name);
                    if (m == null)
                        throw new MissingMethodException(t.Name, name);
                    h.Patch(m, prefix == null ? null : new HarmonyMethod(typeof(Patches), prefix), postfix == null ? null
                        : new HarmonyMethod(typeof(Patches), postfix));
                }
                catch (Exception e)
                {
                    Failed++;
                    Plugin.L.LogError($"hook {t.Name}.{name} failed: {e.Message}");
                }
            }
            P(typeof(MainMenu), "DrawMainMenu", nameof(MenuDrawing), nameof(MenuDrawn));
            P(typeof(MenuPanel), "Button", null, nameof(MenuButtonAdded));
            P(typeof(AIRegister), "Update", nameof(SkipInBattle), null);
            P(typeof(ProjectileRegister), "Sprocket_DamageModelling_IProjectileFactory_Launch", nameof(Launch), null);
            P(typeof(HealthPool), "HealthDelta", nameof(HealthDelta), null, typeof(float), typeof(DamageModifiers));
            P(typeof(HealthPool), "HealthDelta", nameof(HealthDelta), null, typeof(float));
            P(typeof(HealthRegister), "HealthDelta", nameof(RegisterDelta), null, typeof(int), typeof(float),
                typeof(DamageModifiers));
            // blast: the whole tank at once
            P(typeof(HealthRegister), "HealthDelta", nameof(RegisterDelta), null, typeof(float), typeof(DamageModifiers));
            P(typeof(VehicleHealthRegister), "Sprocket_DamageModelling_IDamageApplier_HealthDelta", nameof(RegisterDelta), null,
                typeof(int), typeof(float), typeof(DamageModelDamageModifiers));
            P(typeof(VehicleHealthRegister), "Sprocket_DamageModelling_IDamageApplier_HealthDelta", nameof(RegisterDelta), null,
                typeof(float), typeof(DamageModelDamageModifiers));
            P(typeof(VehicleControlPlayerState), "CycleVehicle", nameof(SkipInBattle), null);
            P(typeof(VehicleControlPlayerState), "SetControlTarget", nameof(SetControlTarget), null);
            P(typeof(DeathmatchGameMode), "RetryAsyncVoid", nameof(Retry), null);
            P(typeof(VehicleDatabase), "GetID", nameof(PartId), null);
            P(typeof(Sprocket.Vehicles.VehicleMeshes.VehicleMeshRegister), "GetNewID", nameof(MeshId), null);
            P(typeof(Sprocket.Blueprints.BlueprintRegister), "GetNewID", nameof(BlueprintId), null);
        }

        private static bool _drawing;
        private static void MenuDrawing(MainMenu __instance)
        {
            Ui.Menu = __instance;
            _drawing = true;
        }

        /// <summary>Our two entries go right below the game's own "Custom Battle".</summary>
        private static void MenuButtonAdded(MenuPanel __instance, string label)
        {
            if (_drawing && label == "Custom Battle")
                AddEntries(__instance);
        }

        private static void MenuDrawn(MenuPanel panel)
        {
            if (_drawing)
            {
                AddEntries(panel);
                Runner.Guard("menu layout", () => panel.Apply());
            }
        }

        private static void AddEntries(MenuPanel panel)
        {
            _drawing = false;
            Runner.Guard("menu buttons", () =>
            {
                panel.Button("Multiplayer Battle",
                    DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Ui.Open(Mode.Battle))), true);
                panel.Button("Shared Editor",
                    DelegateSupport.ConvertDelegate<UnityAction>((Action)(() => Ui.Open(Mode.Editor))), true);
            });
        }

        private static bool SkipInBattle() => !Battle.Active;
        private static bool Launch(ref ProjectileLaunchState launchState, ProjectileTypeID projectileTypeID) => !Battle.Active
            || Battle.OnLaunch(ref launchState, projectileTypeID);
        private static bool HealthDelta(HealthPool __instance, ref float __result)
        {
            if (!Battle.Active || !Battle.BlocksDamage(__instance))
                return true;
            __result = 0;
            return false;
        }

        private static bool RegisterDelta(Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase __instance, ref float __result)
        {
            if (!Battle.Active || !Battle.BlocksDamage(__instance))
                return true;
            __result = 0;
            return false;
        }

        private static bool SetControlTarget(IVehicleBehaviour value, ref ITask __result)
        {
            if (!Battle.Active || Battle.MayControl(value))
                return true;
            __result = ITask.CompletedTask;
            return false;
        }

        private static bool Retry()
        {
            if (!Battle.Active)
                return true;
            Battle.ToMenu();
            return false;
        }

        // New parts get numbers from a range of their own per player, so two people adding parts at the same moment never clash.
        private static void PartId(VehicleDatabase __instance)
        {
            if (EditorSync.Active)
                __instance.nextID = EditorSync.FreeId(0, i => __instance.reg.ContainsKey(new VUID(i)));
        }

        private static void MeshId(Sprocket.Vehicles.VehicleMeshes.VehicleMeshRegister __instance)
        {
            if (EditorSync.Active)
                __instance.nextID = EditorSync.FreeId(1, i => __instance.lookup.ContainsKey(i));
        }

        private static void BlueprintId(Sprocket.Blueprints.BlueprintRegister __instance)
        {
            if (EditorSync.Active)
                __instance.nextID = EditorSync.FreeId(2, i => __instance.lookup.ContainsKey(i));
        }
    }
}
