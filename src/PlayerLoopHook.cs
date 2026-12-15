using System;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace SilksongTAS
{
    /// <summary>
    /// Inserts our callbacks at the very start of EarlyUpdate (before FixedUpdate, InControl and every
    /// MonoBehaviour.Update) and at the end of PostLateUpdate (after the frame's game logic).
    /// Blocking inside the EarlyUpdate callback freezes the whole frame: that is how pause works.
    /// </summary>
    internal static class PlayerLoopHook
    {
        private struct TasFrameStart { }
        private struct TasFrameEnd { }

        public static void Install(Action onFrameStart, Action onFrameEnd)
        {
            var root = PlayerLoop.GetCurrentPlayerLoop();
            bool a = Insert(ref root, typeof(EarlyUpdate), Wrap(typeof(TasFrameStart), onFrameStart), atStart: true);
            bool b = Insert(ref root, typeof(PostLateUpdate), Wrap(typeof(TasFrameEnd), onFrameEnd), atStart: false);
            PlayerLoop.SetPlayerLoop(root);
            Plugin.Log.LogInfo($"PlayerLoop hooks installed: EarlyUpdate={a} PostLateUpdate={b}");
        }

        private static PlayerLoopSystem Wrap(Type marker, Action action) => new PlayerLoopSystem
        {
            type = marker,
            updateDelegate = () =>
            {
                try { action(); }
                catch (Exception e) { Plugin.Log.LogError($"{marker.Name}: {e}"); }
            },
        };

        private static bool Insert(ref PlayerLoopSystem root, Type phase, PlayerLoopSystem system, bool atStart)
        {
            var subs = root.subSystemList;
            if (subs == null) return false;
            for (int i = 0; i < subs.Length; i++)
            {
                if (subs[i].type != phase) continue;
                var old = subs[i].subSystemList ?? Array.Empty<PlayerLoopSystem>();
                var list = new PlayerLoopSystem[old.Length + 1];
                if (atStart)
                {
                    list[0] = system;
                    Array.Copy(old, 0, list, 1, old.Length);
                }
                else
                {
                    Array.Copy(old, 0, list, 0, old.Length);
                    list[old.Length] = system;
                }
                subs[i].subSystemList = list;
                root.subSystemList = subs;
                return true;
            }
            return false;
        }
    }
}
