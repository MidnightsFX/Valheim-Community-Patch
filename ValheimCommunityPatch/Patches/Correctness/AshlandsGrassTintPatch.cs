using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Ashlands grass is tinted by the short meadows grass texture, and wind sweeps its black corner over the blades.
    // A ZoneSystem.SetupLocations postfix gives the grass material the plain white tint its shader uses by default.
    // Ashlands grass no longer has black spots, and is otherwise the same color.
    // Provenance: found and first fixed by Krosshair (ValheimWirePatches).
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZoneSystem))]
    internal static class AshlandsGrassTintPatch {
        internal static FixToggle Enabled;

        // The shader looks the tint up by world position, which it also scales by the blade's sway: this far from the
        // world's center a small sway moves the lookup many meters, so only a tint of one color is free of spots.
        private const string MisplacedTexture = "grass_meadows_short";
        private static readonly int Tint = Shader.PropertyToID("_TerrainColorTex");

        // The game's own material, shared by the short and long grass, and the tint it came with. It
        // outlives the world; Unity null once it is unloaded, and the next world then finds the reloaded one.
        private static Material _material;
        private static Texture _original;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(AshlandsGrassTintPatch),
                ValConfig.SectionCorrectness,
                "Fix Ashlands Grass Black Spots",
                true,
                "Removes the black spots on Ashlands grass.");

            Enabled.SettingChanged += (sender, args) => Apply();
        }

        // The Ashlands grass comes from a location list, which SetupLocations adds to the clutter.
        [HarmonyPostfix]
        [HarmonyPatch("SetupLocations")]
        private static void SetupLocationsPostfix() {
            if (ClutterSystem.instance == null) { return; }

            foreach (ClutterSystem.Clutter clutter in ClutterSystem.instance.m_clutter) {
                InstanceRenderer grass = clutter.m_prefab != null ? clutter.m_prefab.GetComponent<InstanceRenderer>() : null;
                Material material = grass != null ? grass.m_material : null;
                if (material == null || !material.HasProperty(Tint)) { continue; }

                // Matched by the misplaced texture, so a tint the game or another mod has put right is left alone.
                Texture tint = material.GetTexture(Tint);
                if (tint == null || tint.name != MisplacedTexture) { continue; }

                _material = material;
                _original = tint;
                Apply();
                return;
            }
        }

        private static void Apply() {
            if (_material == null || Enabled == null) { return; }

            _material.SetTexture(Tint, Enabled.Value ? Texture2D.whiteTexture : _original);
        }
    }
}
