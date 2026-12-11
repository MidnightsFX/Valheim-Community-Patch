using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Vanilla reads its 12 m biome grid rounded down, so up to 12 m from a border it returns the neighbouring biome.
    // Transpiles GetBiomeSector's gameplay readers (player, weather, map, spawn levels) onto a 2x2-sample lookup.
    // Near borders the player's biome, weather, map name and spawn levels follow the real biome, without log warnings.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(Player), "UpdateBiome")]
    internal static class BiomeSectorLookupPatch {
        private const string FixName = "Fix Biome Sector Lookup";

        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(BiomeSectorLookupPatch),
                ValConfig.SectionCorrectness,
                FixName,
                true,
                "Makes the player's biome, weather, spawn levels and map biome name match the actual biome " +
                "near borders, and silences the 'GetBiome error' warning; turning it on needs a game restart.");
        }

        private static readonly MethodInfo GetBiomeSectorMethod = AccessTools.Method(
            typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeSector), new[] { typeof(Vector3), typeof(bool) });

        private static readonly MethodInfo CorrectedSectorMethod =
            AccessTools.Method(typeof(BiomeSectorLookupPatch), nameof(CorrectedSector));

        private static readonly ConcurrentDictionary<Heightmap.Biome, BiomeSector> Fallbacks =
            new ConcurrentDictionary<Heightmap.Biome, BiomeSector>();

        // Takes the place of the instance call, so the generator arrives as the first argument.
        // The game's answer stands when the fix is off, when the grid is missing or unfinished
        // (vanilla returns its placeholder sectors then), and when another mod answered with a
        // sector of its own: Eternal Hall prefixes GetBiomeSector for boss islands past the grid's
        // edge, land the grid cannot hold because it is rebuilt on every load.
        private static BiomeSector CorrectedSector(WorldGenerator gen, Vector3 worldPos, bool clamp) {
            BiomeSector answer = gen.GetBiomeSector(worldPos, clamp);
            if (!Enabled.Value) { return answer; }

            AltBiomeWorldData data = gen.m_world?.m_biomeData;
            if (data == null || !data.IsReady || !IsGridSector(data, answer)) { return answer; }

            return Lookup(gen, data, worldPos.x, worldPos.z) ?? answer;
        }

        // The grid builds every sector with its world data, which hands the sector the grid's own
        // BiomeTypeInfo for its biome. A sector built without world data, as vanilla's placeholders
        // and other mods' sectors are, carries a BiomeTypeInfo of its own.
        private static bool IsGridSector(AltBiomeWorldData data, BiomeSector sector) =>
            sector != null && data.Biomes.TryGetValue(sector.Biome, out BiomeTypeInfo info) && sector.BiomeType == info;

        private static BiomeSector Lookup(WorldGenerator gen, AltBiomeWorldData data, float wx, float wz) {
            // The array's own bounds, not data.Size: Expand World Size grows the arrays in place
            // and sets Size after them.
            BiomeSector[,] sectors = data.PointSectors;
            int lastX = sectors.GetLength(0) - 1;
            int lastZ = sectors.GetLength(1) - 1;
            if (lastX < 1 || lastZ < 1 || !ToGrid(wx, wz, out float fx, out float fz)) { return null; }

            int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, lastX - 1);
            int z0 = Mathf.Clamp(Mathf.FloorToInt(fz), 0, lastZ - 1);

            // Four samples of one sector around the point: a 2x2 block of one biome is always a
            // single sector, since the flood fill joins 4-connected samples. A biome sliver passing
            // between four agreeing samples is still missed.
            BiomeSector sector = sectors[x0, z0];
            if (sector != null && sectors[x0 + 1, z0] == sector && sectors[x0, z0 + 1] == sector
                && sectors[x0 + 1, z0 + 1] == sector) {
                return sector;
            }

            // Default arguments, as the grid was sampled with.
            Heightmap.Biome biome = gen.GetBiome(wx, wz);

            BiomeSector nearest = null;
            float nearestDistance = float.MaxValue;
            for (int z = Math.Max(z0 - 1, 0); z <= Math.Min(z0 + 2, lastZ); z++) {
                for (int x = Math.Max(x0 - 1, 0); x <= Math.Min(x0 + 2, lastX); x++) {
                    BiomeSector candidate = sectors[x, z];
                    if (candidate == null || candidate.Biome != biome) { continue; }

                    float dx = x - fx;
                    float dz = z - fz;
                    float distance = dx * dx + dz * dz;
                    if (distance >= nearestDistance) { continue; }

                    nearest = candidate;
                    nearestDistance = distance;
                }
            }

            return nearest ?? FallbackSector(biome);
        }

        // Vanilla places sample j at MapSpaceToWorldSpace(j), (j - 1024) * 12 + 6. Reading the
        // origin and spacing back through that method, which Expand World Size patches to resize
        // the grid, gives coordinates in which every sample sits on an integer. The spacing is measured
        // across the whole vanilla width so float rounding at large distances stays out of it.
        // A spacing that is not positive can only come from a broken patch; vanilla answers then.
        private const float SpacingSpan = AltBiomeWorldData.c_textureSize;

        private static bool ToGrid(float wx, float wz, out float fx, out float fz) {
            float origin = AltBiomeWorldData.MapSpaceToWorldSpace(0f);
            float spacing = (AltBiomeWorldData.MapSpaceToWorldSpace(SpacingSpan) - origin) / SpacingSpan;

            fx = (wx - origin) / spacing;
            fz = (wz - origin) / spacing;
            return spacing > 0f;
        }

        private static BiomeSector FallbackSector(Heightmap.Biome biome) {
            if (Fallbacks.TryGetValue(biome, out BiomeSector sector)) { return sector; }

            return Fallbacks.GetOrAdd(biome, CreateFallback);
        }

        private static BiomeSector CreateFallback(Heightmap.Biome biome) {
            Logger.LogDebug(
                $"{FixName}: a patch of {biome} narrower than the biome grid's spacing; it gets a {biome} " +
                "sector with no alt biomes.");
            return new BiomeSector(null, biome);
        }

        // Gameplay readers only, never terrain, vegetation or location placement: paint is worked out
        // on every load but vegetation is saved when land generates, so a corrected lookup there
        // repaints land around its old vegetation and disagrees with peers without the fix.
        private static IEnumerable<CodeInstruction> CorrectLookups(IEnumerable<CodeInstruction> instructions, string site, MethodBase original) {
            if (Enabled == null || !Enabled.Value) { return instructions; }

            return PatchHelper.ReplaceCalls(instructions, GetBiomeSectorMethod, CorrectedSectorMethod, site, expected: 1, patched: original);
        }

        // ---- the player's biome ----------------------------------------------------------------

        private static readonly MethodInfo ZLogWarningMethod =
            AccessTools.Method(typeof(ZLog), nameof(ZLog.LogWarning), new[] { typeof(object) });

        private static readonly MethodInfo SinkMethod =
            AccessTools.Method(typeof(BiomeSectorLookupPatch), nameof(Sink));

        // The debug log, or the game's warning again once the fix is turned off.
        private static void Sink(object message) {
            if (Enabled.Value) {
                Logger.DebugSink(message);
            } else {
                ZLog.LogWarning(message);
            }
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> UpdateBiomeTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            if (Enabled == null || !Enabled.Value) { return instructions; }

            IEnumerable<CodeInstruction> codes = CorrectLookups(instructions, "Player.UpdateBiome", original);
            return PatchHelper.ReplaceCalls(codes, ZLogWarningMethod, SinkMethod, "Player.UpdateBiome", expected: 1, patched: original);
        }

        // ---- other readers ---------------------------------------------------------------------

        [HarmonyPatch]
        internal static class EnvironmentHook {
            // The biome whose weather plays, and the alt-biome environment that overrides it.
            [HarmonyTranspiler]
            [HarmonyPriority(Priority.Last)]
            [HarmonyPatch(typeof(EnvMan), "GetBiome")]
            private static IEnumerable<CodeInstruction> Biome(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
                CorrectLookups(instructions, "EnvMan.GetBiome", original);

            [HarmonyTranspiler]
            [HarmonyPriority(Priority.Last)]
            [HarmonyPatch(typeof(EnvMan), "GetEnvironmentOverride")]
            private static IEnumerable<CodeInstruction> Override(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
                CorrectLookups(instructions, "EnvMan.GetEnvironmentOverride", original);
        }

        // The biome name shown on the map.
        [HarmonyPatch(typeof(Minimap), "UpdateBiome")]
        internal static class MapLabelHook {
            [HarmonyTranspiler]
            [HarmonyPriority(Priority.Last)]
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
                CorrectLookups(instructions, "Minimap.UpdateBiome", original);
        }

        // Alt biomes scale the chance of a spawned creature levelling up.
        [HarmonyPatch]
        internal static class SpawnLevelHook {
            [HarmonyTranspiler]
            [HarmonyPriority(Priority.Last)]
            [HarmonyPatch(typeof(SpawnSystem), nameof(SpawnSystem.GetLevelUpChance), typeof(Vector3), typeof(float))]
            private static IEnumerable<CodeInstruction> SpawnSystemChance(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
                CorrectLookups(instructions, "SpawnSystem.GetLevelUpChance", original);

            [HarmonyTranspiler]
            [HarmonyPriority(Priority.Last)]
            [HarmonyPatch(typeof(SpawnArea), nameof(SpawnArea.GetLevelUpChance))]
            private static IEnumerable<CodeInstruction> SpawnAreaChance(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
                CorrectLookups(instructions, "SpawnArea.GetLevelUpChance", original);
        }

        // Diagnostic only: vanilla rebuilds the grid from scratch on every world load and join.
        [HarmonyPatch(typeof(AltBiomeWorldData), nameof(AltBiomeWorldData.VerifyBiomeData))]
        internal static class GridBuildHook {
            // Only with debug logging on at startup: any hook on world generation turns off Valheim
            // AVX's parallel terrain build and noise kernels.
            private static bool Prepare() => Logger.DebugEnabled;

            [HarmonyPrefix]
            private static void Prefix(out Stopwatch __state) => __state = Stopwatch.StartNew();

            [HarmonyPostfix]
            private static void Postfix(World world, Stopwatch __state) {
                Logger.LogDebug(
                    $"Biome grid for '{world?.m_name}' built in {__state.ElapsedMilliseconds} ms, " +
                    $"{world?.m_biomeData?.Sectors.Count ?? 0} sectors.");
            }
        }
    }
}
