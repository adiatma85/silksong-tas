using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SilksongTAS
{
    [Serializable]
    public sealed class CheckpointMeta
    {
        public string name;
        public int slot;
        public string scene;
        public string respawnScene;
        public string respawnMarkerName;
        public string entryGateName;
        public float heroX;
        public float heroY;
        public bool facingRight;
        public int permadeathMode;
        public bool hasSeed;
        public int seed;
        public float playTime;
        public string savedAtUtc;
    }

    /// <summary>
    /// Scene/save-level checkpoints stored under BepInEx/SilksongTAS/checkpoints/.
    /// Each checkpoint writes two files:
    ///   &lt;name&gt;.save.json  — full SaveGameData (PlayerData + SceneData) via Silksong's SaveDataUtility
    ///   &lt;name&gt;.meta.json  — lightweight metadata (slot, scene, entry gate, hero position, RNG seed)
    /// </summary>
    internal static class Checkpoints
    {
        public static string Dir => Path.Combine(Plugin.DataDir, "checkpoints");

        public static bool IsValidName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        public static string SavePath(string name) => Path.Combine(Dir, $"{name}.save.json");
        public static string MetaPath(string name) => Path.Combine(Dir, $"{name}.meta.json");

        public static bool Save(string name, int? seed, out string error)
        {
            error = null;
            if (!IsValidName(name))
            {
                error = $"invalid checkpoint name '{name}' (use letters, digits, '_' or '-')";
                return false;
            }

            var gm = GameManager._instance;
            if (gm == null || gm.IsMenuScene() || gm.playerData == null)
            {
                error = $"cannot save checkpoint '{name}': not in a gameplay scene (scene={gm?.sceneName ?? "null"})";
                return false;
            }

            int slot = gm.profileID > 0 ? gm.profileID : gm.playerData.profileID;
            if (slot < 1 || slot > 4) slot = 4;

            try
            {
                Directory.CreateDirectory(Dir);

                // Flush current room's persistent objects into sceneData before snapshotting.
                gm.SaveLevelState();
                var saveData = gm.CreateSaveGameData(slot);
                var saveJson = SaveDataUtility.SerializeSaveData(saveData, null);

                var hero = HeroController.instance;
                Vector3 pos = hero != null
                    ? (hero.Body != null ? (Vector3)hero.Body.position : hero.transform.position)
                    : Vector3.zero;
                bool facingRight = hero != null && hero.cState != null && hero.cState.facingRight;

                var entryGate = Traverse.Create(gm).Field<string>("entryGateName").Value ?? "";

                var meta = new CheckpointMeta
                {
                    name = name,
                    slot = slot,
                    scene = gm.sceneName ?? "",
                    respawnScene = saveData.playerData?.respawnScene ?? "",
                    respawnMarkerName = saveData.playerData?.respawnMarkerName ?? "",
                    entryGateName = entryGate,
                    heroX = pos.x,
                    heroY = pos.y,
                    facingRight = facingRight,
                    permadeathMode = saveData.playerData != null ? (int)saveData.playerData.permadeathMode : 0,
                    hasSeed = seed.HasValue,
                    seed = seed ?? 0,
                    playTime = saveData.playerData != null ? saveData.playerData.playTime : 0f,
                    savedAtUtc = DateTime.UtcNow.ToString("o"),
                };

                var utf8 = new UTF8Encoding(false);
                WriteAtomic(SavePath(name), saveJson, utf8);
                WriteAtomic(MetaPath(name), JsonUtility.ToJson(meta, true), utf8);

                Plugin.Log.LogInfo(
                    $"Checkpoint saved: '{name}' slot={slot} scene={meta.scene} respawn={meta.respawnScene}/{meta.respawnMarkerName} " +
                    $"gate={meta.entryGateName} pos=({meta.heroX:F2},{meta.heroY:F2}) steel={meta.permadeathMode}");
                return true;
            }
            catch (Exception e)
            {
                error = $"save checkpoint '{name}' failed: {e.Message}";
                Plugin.Log.LogError(error);
                return false;
            }
        }

        public static bool Load(string name, out CheckpointMeta meta, out SaveGameData saveData, out string error)
        {
            meta = null;
            saveData = null;
            error = null;

            if (!IsValidName(name))
            {
                error = $"invalid checkpoint name '{name}'";
                return false;
            }

            var savePath = SavePath(name);
            var metaPath = MetaPath(name);
            if (!File.Exists(savePath) || !File.Exists(metaPath))
            {
                error = $"checkpoint '{name}' not found in {Dir}";
                return false;
            }

            try
            {
                var metaJson = File.ReadAllText(metaPath, Encoding.UTF8);
                meta = JsonUtility.FromJson<CheckpointMeta>(metaJson);
                var saveJson = File.ReadAllText(savePath, Encoding.UTF8);
                saveData = SaveDataUtility.DeserializeSaveData<SaveGameData>(saveJson);
                if (saveData == null || saveData.playerData == null)
                {
                    error = $"checkpoint '{name}' deserialized to null SaveGameData";
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                error = $"load checkpoint '{name}' failed: {e.Message}";
                Plugin.Log.LogError(error);
                return false;
            }
        }

        public static string[] List()
        {
            if (!Directory.Exists(Dir)) return Array.Empty<string>();
            return Directory.GetFiles(Dir, "*.meta.json")
                .Select(p => Path.GetFileName(p))
                .Select(f => f.Substring(0, f.Length - ".meta.json".Length))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static void WriteAtomic(string path, string content, Encoding encoding)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content, encoding);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }
}
