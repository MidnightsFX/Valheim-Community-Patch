using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Terrain {
    // An edit before a zone's saved compiler loads makes an empty spare, and the cleanup deletes across zones.
    // Prefixes GetAndCreateTerrainCompiler to spawn the saved compiler, and TryCleanInvalidTCs to clean per zone.
    // Edits made right after arriving are kept, and a neighboring zone's raised ground and paint are never wiped.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(TerrainComp))]
    internal static class TerrainCompDuplicatePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(TerrainCompDuplicatePatch),
                ValConfig.SectionTerrain,
                "Fix Terrain Compiler Duplicates",
                true,
                "Keeps terrain edits made just after arriving in a zone, and stops a spare terrain compiler's " +
                "cleanup wiping a neighboring zone's edits, both of which cracked the ground along zone borders.");
        }

        private static readonly List<TerrainComp> Spares = new List<TerrainComp>();

        // Vanilla keeps the single most edited compiler of the whole set, which holds every zone that doubled
        // since the last cleanup, and never redraws the zone. Here each zone keeps its own most edited one,
        // an unowned spare is claimed first so its ZDO goes too, and the kept one's heightmap is poked.
        [HarmonyPrefix]
        [HarmonyPatch("TryCleanInvalidTCs")]
        private static bool TryCleanInvalidTCsPrefix(TerrainComp __instance) {
            if (Enabled == null || !Enabled.Value) { return true; }

            HashSet<TerrainComp> duplicates = TerrainComp.s_duplicateInstances;
            // Vanilla acts only from a compiler that is in the set.
            if (duplicates.Count == 0 || !duplicates.Contains(__instance)) { return false; }

            foreach (IGrouping<Vector2s, TerrainComp> zone in duplicates
                         .Where(tc => tc != null)
                         .GroupBy(tc => ZoneSystem.GetZone(tc.transform.position))) {
                List<TerrainComp> compilers = zone.OrderBy(tc => tc.m_operations).ToList();
                if (compilers.Count < 2) { continue; }

                TerrainComp kept = compilers[compilers.Count - 1];
                Spares.Clear();
                Spares.AddRange(compilers.Take(compilers.Count - 1));
                foreach (TerrainComp spare in Spares) {
                    if (spare.m_nview != null && spare.m_nview.IsValid() && !spare.m_nview.HasOwner()) {
                        spare.m_nview.ClaimOwnership();
                    }

                    int operations = spare.m_operations;
                    ZNetScene.instance.Destroy(spare.gameObject);
                    TerrainComp.s_instances.Remove(spare);
                    ZLog.LogWarning(
                        $"Removed duplicate terrain compiler with {operations} operations performed on it " +
                        $"(zone {zone.Key.x},{zone.Key.y}; kept the one with {kept.m_operations}).");
                }

                Spares.Clear();
                if (kept.m_hmap != null) { kept.m_hmap.Poke(); }
            }

            duplicates.Clear();
            return false;
        }

        private static string s_compilerName;
        private static int s_compilerHash;

        /// <summary>
        /// Adds to <paramref name="saved"/> the compiler ZDOs this peer knows for the heightmap's zone, spawned or not;
        /// with <paramref name="saved"/> null, stops at the first that holds any edits. True when there is one.
        /// </summary>
        internal static bool FindSavedCompilers(Heightmap hmap, List<ZDO> saved) {
            if (hmap.m_terrainCompilerPrefab == null || ZDOMan.instance == null) { return false; }

            string name = hmap.m_terrainCompilerPrefab.name;
            if (name != s_compilerName) {
                s_compilerName = name;
                s_compilerHash = name.GetStableHashCode();
            }

            Vector2s zone = ZoneSystem.GetZone(hmap.transform.position);
            uint index = ZoneSystem.SectorToIndex(zone).Sector;
            List<ZDO>[] bySector = ZDOMan.instance.m_objectsBySector;
            if (bySector == null || index >= (uint)bySector.Length || bySector[index] == null) { return false; }

            // Index 0 also holds zones outside the grid, so the zone is checked by position too.
            bool any = false;
            foreach (ZDO zdo in bySector[index]) {
                if (zdo == null || zdo.GetPrefab() != s_compilerHash || ZoneSystem.GetZone(zdo.GetPosition()) != zone) { continue; }
                if (saved == null) {
                    if (zdo.GetByteArray(ZDOVars.s_TCData) != null) { return true; }
                    continue;
                }

                saved.Add(zdo);
                any = true;
            }
            return any;
        }

        // Spawns the zone's saved compiler before vanilla would make an empty spare for the edit. A client that
        // has not received the saved compiler yet still makes a spare, which the cleanup handles.
        [HarmonyPatch(typeof(Heightmap), nameof(Heightmap.GetAndCreateTerrainCompiler))]
        private static class SpawnSavedCompilerHook {
            private static readonly List<ZDO> Saved = new List<ZDO>();

            [HarmonyPrefix]
            private static void Prefix(Heightmap __instance) {
                if (Enabled == null || !Enabled.Value) { return; }
                if (__instance == null || __instance.IsDistantLod || __instance.m_terrainCompilerPrefab == null) { return; }
                if (ZNetScene.instance == null || ZDOMan.instance == null) { return; }

                Vector3 center = __instance.transform.position;
                if (TerrainComp.FindTerrainCompiler(center) != null) { return; }

                Saved.Clear();
                if (!FindSavedCompilers(__instance, Saved)) { return; }
                Vector2s zone = ZoneSystem.GetZone(center);

                TerrainComp recovered = null;
                foreach (ZDO zdo in Saved) {
                    ZNetView view = ZNetScene.instance.FindInstance(zdo);
                    if (view == null) {
                        ZNetScene.instance.CreateObject(zdo);
                        Logger.LogDebug($"Spawned the saved terrain compiler of zone {zone.x},{zone.y} early for an edit that reached it first.");
                    } else if (view.TryGetComponent(out TerrainComp stuck) && !stuck.m_initialized) {
                        // Spawned before its heightmap; Fix Terrain Compiler Init Race brings it back.
                        if (TerrainCompNullHmapPatch.Recover(stuck)) { recovered = stuck; }
                    }
                }
                Saved.Clear();

                // After the loop, which would otherwise spawn a duplicate again as soon as it was removed.
                if (recovered != null) { recovered.TryCleanInvalidTCs(); }

                // With several saved for the zone, the edit goes to the most edited, the one the cleanup keeps.
                List<TerrainComp> found = TerrainComp.FindAllTerrainCompilers(center);
                if (found.Count == 0) { return; }
                TerrainComp kept = found.OrderByDescending(tc => tc.m_operations).First();
                if (found.Count > 1) {
                    TerrainComp.s_instances.Remove(kept);
                    TerrainComp.s_instances.Insert(0, kept);
                }

                // An unowned compiler's edits go to nobody (RPC_ApplyOperation runs on the owner only); vanilla's
                // new compiler would have been this peer's.
                if (kept.m_nview != null && kept.m_nview.IsValid() && !kept.m_nview.HasOwner()) { kept.m_nview.ClaimOwnership(); }
            }
        }
    }
}
