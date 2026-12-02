using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Repeated Ground Lookups: Character.UpdateLava casts a 10 km ray for the ground under every owned character each physics step, though only Ashlands and Deep North logic reads the result.
    // Prefixes UpdateLava to skip that lookup outside those two biomes until the character has moved a metre, and to run vanilla unchanged inside them.
    // Creatures and players elsewhere cost less to simulate, and idle ones no longer look up the ground at all.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(Character))]
    internal static class GroundLookupReusePatch {
        private const string FixName = "Fix Repeated Ground Lookups";
        private const float RefreshDistanceSqr = 1f;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(GroundLookupReusePatch));

        private static readonly TakeoverCheck Takeover = new TakeoverCheck(
            typeof(GroundLookupReusePatch),
            AccessTools.DeclaredMethod(typeof(Character), "UpdateLava"),
            transpilers: true,
            owners => $"Character.UpdateLava is changed by {owners}, so '{FixName}' stands down.");

        // The lookup fills m_lastGroundHeight, m_lastBiome and m_lastHeightmap. Besides the Ashlands code
        // after it, only the deep snow slowdown and footprints read them, and only when the biome is the
        // Deep North. m_lastGroundHeight keeps the position of the last lookup, which is where the next
        // one is measured from.
        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch("UpdateLava")]
        private static bool UpdateLavaPrefix(Character __instance, float dt, bool __runOriginal) {
            if (!__runOriginal || ApiSwitch.Off) { return true; }

            Vector3 position = __instance.transform.position;
            Vector3 lastLookup = __instance.m_lastGroundHeight;
            float dx = position.x - lastLookup.x;
            float dz = position.z - lastLookup.z;
            if (dx * dx + dz * dz >= RefreshDistanceSqr) { return true; }

            // The last lookup's biome covers a mod that moves the biomes; the map test covers walking in.
            Heightmap.Biome biome = __instance.m_lastBiome;
            if (biome == Heightmap.Biome.AshLands || biome == Heightmap.Biome.DeepNorth) { return true; }
            if (WorldGenerator.IsAshlands(position.x, position.z) || WorldGenerator.IsDeepnorth(position.x, position.z)) { return true; }

            if (Takeover.TakenOver) { return true; }

            // Vanilla's own work ahead of its Ashlands check, less the lookup.
            __instance.m_lavaTimer += dt;
            __instance.m_aboveOrInLavaTimer += dt;
            return false;
        }
    }
}
