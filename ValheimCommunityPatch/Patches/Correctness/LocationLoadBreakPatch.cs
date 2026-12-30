using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Pieces of locations and dungeons are saved with the pre-snow flag, which skips the 30 s wait before support is judged.
    // A WearNTear.ShouldUpdate postfix holds a flagged piece to the wait, and only brings its Deep North snow forward.
    // Ruins no longer lose supported pieces because the pieces around them had not loaded yet.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(WearNTear), "ShouldUpdate")]
    internal static class LocationLoadBreakPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(LocationLoadBreakPatch),
                ValConfig.SectionCorrectness,
                "Fix Locations Breaking On Load",
                true,
                "Stops ruins, villages and dungeons losing pieces when they load, because the game checked " +
                "a piece's support before the pieces around it had loaded.");
        }

        // The game's own wait in ShouldUpdate.
        private const float LoadWaitSeconds = 30f;

        [HarmonyPostfix]
        private static void Postfix(WearNTear __instance, float time, ref bool __result) {
            if (!__result || Enabled == null || !Enabled.Value) { return; }

            // Negative for a piece a player just built, which is judged at once.
            if (__instance.m_createTime < 0f || time - __instance.m_createTime > LoadWaitSeconds) { return; }

            __result = false;
            AddPreSnow(__instance);
        }

        // UpdateWear's pre-snow step, the one thing the flag is for: without it a Deep North location would
        // stand bare until the wait is over. UpdateWear only asks ShouldUpdate for a piece this machine owns.
        private static void AddPreSnow(WearNTear piece) {
            if (!piece.m_addPreSnow || ZNetScene.instance.OutsideActiveArea(piece.transform.position)) { return; }

            piece.UpdateBiome();
            if (piece.m_biome != Heightmap.Biome.DeepNorth || piece.m_snowBuildup >= 1f || !piece.CanHaveSnow()) { return; }

            piece.m_snowBuildup = 1f;
            piece.m_addPreSnow = false;

            ZDO zdo = piece.m_nview.GetZDO();
            zdo.Set(ZDOVars.s_preSnow, false);
            zdo.Set(ZDOVars.s_snow, 1f);
        }
    }
}
