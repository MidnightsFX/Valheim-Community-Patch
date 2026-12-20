using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Mod asset bundles carry their own copies of game shaders built for one graphics API, which draw pink on any other.
    // Postfixes FejdStartup.Start, ZNetScene.Awake and ZoneSystem.Start to move every loaded material on such a copy to the game's working one.
    // Mod effects, items and creatures draw as intended on Linux and Vulkan, which most mod bundles are not built for.
    [PatchSide(Side.Client)]
    [HarmonyPatch]
    internal static class UnsupportedShaderPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(UnsupportedShaderPatch),
                ValConfig.SectionCorrectness,
                "Fix Pink Mod Materials",
                true,
                "Moves materials whose shader this graphics card cannot run, usually a mod's copy of a game shader, " +
                "onto the game's own working copy so they no longer draw pink.");
        }

        // Unity's stand-in for a material with no usable shader, such as an empty slot Jotunn fills. It runs nowhere.
        private const string ErrorShader = "Hidden/InternalErrorShader";

        // Jotunn's placeholders. It swaps them for the game's own materials and shaders, so those still loaded are never drawn.
        private const string JotunnMock = "JVLmock_";

        private static readonly HashSet<string> ReportedStuck = new HashSet<string>();

        // The game's prefabs as its scene lists them, and how many of their materials use each shader.
        private static readonly List<GameObject> GamePrefabs = new List<GameObject>();
        private static readonly Dictionary<Shader, int> GameUses = new Dictionary<Shader, int>();

        // Checked again on later passes: in the main menu the game's prefabs are not there yet to tell its copy by.
        private static readonly HashSet<Material> Moved = new HashSet<Material>();

        // Jotunn swaps a prefab's materials for copies each time it resolves mock references, and gives the copies
        // whichever loaded shader of that name it finds last, working or not: items in the main menu, custom prefabs
        // in ZNetScene.Awake, the rest at ZoneSystem.Start. So every loaded material is checked again after each.
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(FejdStartup), "Start")]
        private static void MenuPostfix() => Pass(report: false);

        // First, because mods add their own prefabs to these lists in this method.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static void SceneAwakePrefix(ZNetScene __instance) {
            GameUses.Clear();
            GamePrefabs.Clear();
            GamePrefabs.AddRange(__instance.m_prefabs);
            GamePrefabs.AddRange(__instance.m_nonNetViewPrefabs);
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static void SceneAwakePostfix() => Pass(report: false);

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(ZoneSystem), "Start")]
        private static void ZoneStartPostfix() {
            Pass(report: true);
            GamePrefabs.Clear();
        }

        private static void Pass(bool report) {
            if (Enabled == null || !Enabled.Value) { return; }
            long start = Stopwatch.GetTimestamp();

            Dictionary<string, List<Shader>> working = new Dictionary<string, List<Shader>>();
            HashSet<Shader> broken = new HashSet<Shader>();
            foreach (Shader s in Resources.FindObjectsOfTypeAll<Shader>()) {
                if (s == null) { continue; }
                if (s.isSupported) {
                    if (!working.TryGetValue(s.name, out List<Shader> copies)) { working.Add(s.name, copies = new List<Shader>()); }
                    copies.Add(s);
                } else if (s.name != ErrorShader && !s.name.StartsWith(JotunnMock, StringComparison.Ordinal)) {
                    broken.Add(s);
                }
            }
            Moved.RemoveWhere(m => m == null);
            if (broken.Count == 0 && Moved.Count == 0) { return; }

            Dictionary<Shader, int> uses = new Dictionary<Shader, int>();
            List<Material> affected = new List<Material>();
            foreach (Material m in Resources.FindObjectsOfTypeAll<Material>()) {
                if (m == null || m.shader == null) { continue; }
                Count(uses, m.shader);
                if (!broken.Contains(m.shader) && !Moved.Contains(m)) { continue; }
                if (!m.name.StartsWith(JotunnMock, StringComparison.Ordinal)) { affected.Add(m); }
            }
            if (affected.Count == 0) { return; }
            CountGameUses();

            // Mods' bundles load before the game's, so the first copy that runs is often another mod's.
            Dictionary<string, Shader> best = working.ToDictionary(kv => kv.Key, kv => kv.Value.Count == 1 ? kv.Value[0] : kv.Value
                .OrderByDescending(s => Uses(GameUses, s)).ThenByDescending(s => Uses(uses, s)).First());

            Dictionary<string, int> moved = new Dictionary<string, int>();
            Dictionary<string, string> stuck = new Dictionary<string, string>();
            foreach (Material m in affected) {
                Shader from = m.shader;
                if (!best.TryGetValue(from.name, out Shader to)) {
                    if (report && !stuck.ContainsKey(from.name)) { stuck.Add(from.name, m.name); }
                    continue;
                }
                if (to == from) { continue; }

                // Setting a shader resets the material's own render queue; one equal to the old shader's was its default.
                int queue = m.renderQueue;
                bool ownQueue = queue != from.renderQueue;
                m.shader = to;
                if (ownQueue) { m.renderQueue = queue; }

                Moved.Add(m);
                if (broken.Contains(from)) { Count(moved, from.name); }
            }

            if (moved.Count > 0) {
                Logger.LogInfo(
                    $"Moved {moved.Values.Sum()} materials whose shader this graphics card cannot run, copies most likely " +
                    "shipped in mods' asset bundles, to the game's working shader of the same name: " +
                    string.Join(", ", moved.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value})")) + ".");
            }
            foreach (KeyValuePair<string, string> kv in stuck) {
                if (!ReportedStuck.Add(kv.Key)) { continue; }
                Logger.LogWarning(
                    $"Shader '{kv.Key}' (material '{kv.Value}' among others) cannot run on this graphics card and the game " +
                    "has no copy of it, so it draws pink. The mod that ships it needs its asset bundle built for this graphics API.");
            }
            Logger.LogDebug($"Fix Pink Mod Materials: pass took {(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} ms.");
        }

        private static void CountGameUses() {
            if (GameUses.Count > 0) { return; }

            HashSet<Material> seen = new HashSet<Material>();
            foreach (GameObject prefab in GamePrefabs) {
                if (prefab == null) { continue; }
                foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true)) {
                    foreach (Material m in renderer.sharedMaterials) {
                        if (m != null && m.shader != null && seen.Add(m)) { Count(GameUses, m.shader); }
                    }
                }
            }
        }

        private static int Uses<T>(Dictionary<T, int> counts, T key) => counts.TryGetValue(key, out int n) ? n : 0;

        private static void Count<T>(Dictionary<T, int> counts, T key) => counts[key] = Uses(counts, key) + 1;
    }
}
