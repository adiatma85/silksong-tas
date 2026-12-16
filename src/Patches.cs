using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using InControl;
using UnityEngine;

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

        // Dedicated deterministic RNG stream for PlayMaker gameplay/boss AI actions,
        // completely isolated from ambient visual/audio/particle UnityEngine.Random calls.
        private static UnityEngine.Random.State _gameplayRng;
        private static bool _gameplayRngReady;
        private static int _gameplayRngDepth;

        internal static void SeedGameplayRng(int seed)
        {
            var prev = UnityEngine.Random.state;
            UnityEngine.Random.InitState(seed);
            _gameplayRng = UnityEngine.Random.state;
            _gameplayRngReady = true;
            // Also seed global Random so non-FSM gameplay starts consistently.
            UnityEngine.Random.InitState(seed);
            _ = prev;
        }

        internal static UnityEngine.Random.State GetGameplayRngState() =>
            _gameplayRngReady ? _gameplayRng : UnityEngine.Random.state;

        private static readonly string[] GameplayActionPrefixes =
        {
            "SendRandomEvent",
            "RandomEvent",
            "RandomWait",
            "WaitRandom",
            "RandomFloat",
            "RandomInt",
            "RandomBool",
            "SelectRandom",
            "SpawnRandomObjects",
            "CreateObjectsRandom",
            "GetRandomChild",
            "GetRandomObject",
            "GetRandomFromChildList",
            "ArrayGetRandom",
            "ArrayListGetRandom",
            "FloatAddRandom",
            "RandomVector",
            "Vector2RandomValue",
            "RandomlyFlip",
            "SetBoolValueAtRandomTime",
            "TranslateRandom",
        };

        /// <summary>
        /// Dynamically patches OnEnter/OnUpdate on gameplay PlayMaker random actions so boss/enemy AI
        /// draws from _gameplayRng instead of the shared global UnityEngine.Random stream.
        /// </summary>
        internal static void InstallGameplayRngIsolation(Harmony harmony)
        {
            var asm = typeof(GameManager).Assembly;
            var prefix = new HarmonyMethod(typeof(Patches), nameof(GameplayRngPrefix));
            var postfix = new HarmonyMethod(typeof(Patches), nameof(GameplayRngPostfix));
            int patchedMethods = 0;
            int patchedTypes = 0;

            foreach (var t in asm.GetTypes())
            {
                if (t.Namespace != "HutongGames.PlayMaker.Actions" || t.IsAbstract) continue;
                var name = t.Name;
                if (name.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Sound", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Voice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Material", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Color", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Animation", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                bool match = false;
                for (int i = 0; i < GameplayActionPrefixes.Length; i++)
                {
                    if (name.StartsWith(GameplayActionPrefixes[i], StringComparison.Ordinal))
                    {
                        match = true;
                        break;
                    }
                }
                if (!match) continue;

                bool typePatched = false;
                foreach (var mName in new[] { "OnEnter", "OnUpdate" })
                {
                    var m = t.GetMethod(mName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (m == null || !m.HasMethodBody()) continue;
                    try
                    {
                        harmony.Patch(m, prefix: prefix, postfix: postfix);
                        patchedMethods++;
                        typePatched = true;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning($"GameplayRng patch skipped {name}.{mName}: {e.Message}");
                    }
                }
                if (typePatched) patchedTypes++;
            }

            Plugin.Log.LogInfo($"Gameplay RNG isolation patched {patchedMethods} methods across {patchedTypes} PlayMaker actions");
        }

        private static void GameplayRngPrefix(out UnityEngine.Random.State __state)
        {
            __state = UnityEngine.Random.state;
            if (!TasRunner.OverridingInput || !_gameplayRngReady) return;
            if (_gameplayRngDepth++ == 0)
                UnityEngine.Random.state = _gameplayRng;
        }

        private static void GameplayRngPostfix(UnityEngine.Random.State __state)
        {
            if (!TasRunner.OverridingInput || !_gameplayRngReady) return;
            if (--_gameplayRngDepth == 0)
            {
                _gameplayRng = UnityEngine.Random.state;
                UnityEngine.Random.state = __state;
            }
        }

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

        internal static bool TraceRng;
        internal static System.IO.StreamWriter RngTraceWriter;

        private static void RecordRngCall(string api)
        {
            if (!TraceRng || !TasRunner.OverridingInput || RngTraceWriter == null) return;
            var st = new System.Diagnostics.StackTrace(3, false);
            string caller = "";
            for (int i = 0; i < st.FrameCount && i < 6; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                if (m == null) continue;
                var tn = m.DeclaringType?.Name ?? "";
                if (tn == "Random" || tn.Contains("TraceRng")) continue;
                caller = $"{tn}.{m.Name}";
                if (i + 1 < st.FrameCount)
                {
                    var m2 = st.GetFrame(i + 1)?.GetMethod();
                    if (m2 != null) caller += $" <- {m2.DeclaringType?.Name}.{m2.Name}";
                }
                break;
            }
            RngTraceWriter.WriteLine($"{TasRunner.PostWaitFrame},{TasRunner.Frame},{api},{caller}");
        }

        [HarmonyPatch(typeof(UnityEngine.Random), "Range", new[] { typeof(float), typeof(float) })]
        private static class TraceRngRangeFloat
        {
            private static void Prefix() => RecordRngCall("RangeF");
        }

        [HarmonyPatch(typeof(UnityEngine.Random), "Range", new[] { typeof(int), typeof(int) })]
        private static class TraceRngRangeInt
        {
            private static void Prefix() => RecordRngCall("RangeI");
        }

        [HarmonyPatch(typeof(UnityEngine.Random), "get_value")]
        private static class TraceRngValue
        {
            private static void Prefix() => RecordRngCall("Value");
        }
    }
}
