using System.Collections.Generic;
using HarmonyLib;
using InControl;

namespace SilksongTAS
{
    internal static class Patches
    {
        // PlayerAction.Name (from HeroActions' CreatePlayerAction calls) -> TAS key.
        private static readonly Dictionary<string, TasKeys> ActionKeys = new Dictionary<string, TasKeys>
        {
            ["Left"] = TasKeys.Left, ["Right"] = TasKeys.Right, ["Up"] = TasKeys.Up, ["Down"] = TasKeys.Down,
            ["Jump"] = TasKeys.Jump, ["Attack"] = TasKeys.Attack, ["Dash"] = TasKeys.Dash, ["Cast"] = TasKeys.Cast,
            ["Quick Cast"] = TasKeys.QuickCast, ["Super Dash"] = TasKeys.SuperDash, ["Dream Nail"] = TasKeys.DreamNail,
            ["Taunt"] = TasKeys.Taunt, ["Quick Map"] = TasKeys.QuickMap, ["openInventory"] = TasKeys.Inventory,
            ["Pause"] = TasKeys.Pause, ["Submit"] = TasKeys.MenuSubmit, ["Cancel"] = TasKeys.MenuCancel,
            ["Evade"] = TasKeys.Evade,
        };

        private static readonly AccessTools.FieldRef<OneAxisInputControl, bool> OwnerEnabled =
            AccessTools.FieldRefAccess<OneAxisInputControl, bool>("ownerEnabled");

        private static readonly AccessTools.FieldRef<float> InControlCurrentTime =
            AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(typeof(InputManager), "currentTime"));

        internal static float ReadInControlTime() => InControlCurrentTime();

        /// <summary>GameManager caches a random seed per recently visited scene (cleared only in ReturnToMainMenu).</summary>
        internal static void ClearSceneSeedTrackers()
        {
            var gm = GameManager._instance;
            if (gm == null) return;
            var list = Traverse.Create(gm).Field("sceneSeedTrackers").GetValue() as System.Collections.IList;
            list?.Clear();
        }

        internal static string InControlUpdateMode()
        {
            var mgr = UnityEngine.Object.FindAnyObjectByType<InControlManager>();
            return mgr != null ? mgr.updateMode.ToString() : "no InControlManager";
        }

        /// <summary>
        /// Replace the binding read for every HeroActions action while the TAS runs: the action sees exactly
        /// the scripted value (1 or 0) and real keyboard/gamepad input is ignored. Two-axis actions
        /// (MoveVector, RightStick) are derived from these one-axis actions afterwards, so they follow.
        /// </summary>
        [HarmonyPatch(typeof(PlayerAction), "UpdateBindings")]
        private static class OverrideHeroActions
        {
            private static bool Prefix(PlayerAction __instance, ulong updateTick, float deltaTime)
            {
                if (!TasRunner.OverridingInput || !(__instance.Owner is HeroActions)) return true;

                float value = ActionKeys.TryGetValue(__instance.Name, out var key) && (TasRunner.CurrentKeys & key) != 0 ? 1f : 0f;
                __instance.UpdateWithValue(value, updateTick, deltaTime);
                __instance.Commit();
                OwnerEnabled(__instance) = __instance.Owner.Enabled;
                return false;
            }
        }

        /// <summary>InControl times inputs with Time.realtimeSinceStartup; give it the TAS clock instead.</summary>
        [HarmonyPatch(typeof(InputManager), "UpdateCurrentTime")]
        private static class InControlClock
        {
            private static bool Prefix()
            {
                if (!TasRunner.OverridingInput) return true;
                InControlCurrentTime() = TasRunner.InControlTime;
                return false;
            }
        }

        /// <summary>
        /// CameraShakeManager is purely visual and driven by wall-clock timers; isolate its Random calls
        /// so visual camera shake never shifts the global UnityEngine.Random gameplay sequence.
        /// </summary>
        [HarmonyPatch(typeof(CameraShakeProfile), "GetOffsetAndRotation")]
        private static class IsolateCameraShakeRng
        {
            private static void Prefix(out UnityEngine.Random.State __state)
            {
                __state = UnityEngine.Random.state;
            }

            private static void Postfix(UnityEngine.Random.State __state)
            {
                if (TasRunner.OverridingInput)
                    UnityEngine.Random.state = __state;
            }
        }
    }
}
