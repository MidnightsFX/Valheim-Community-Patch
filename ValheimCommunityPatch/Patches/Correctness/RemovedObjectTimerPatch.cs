using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // An object destroyed in a physics step loses its ZDO before its timers next run, and two of them read it unchecked.
    // Prefixes MineRock.UpdateVisability and Sign.UpdateText to skip them once the ZDO is gone.
    // Mining out a leviathan or meteorite, or destroying a sign, no longer logs an error.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class RemovedObjectTimerPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(RemovedObjectTimerPatch),
                ValConfig.SectionCorrectness,
                "Fix Removed Object Errors",
                true,
                "Stops an error now and then when a sign is destroyed or a leviathan, meteorite or other " +
                "multi-part rock is mined out.");
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MineRock), nameof(MineRock.UpdateVisability))]
        [HarmonyPatch(typeof(Sign), nameof(Sign.UpdateText))]
        private static bool Prefix(ZNetView ___m_nview) =>
            Enabled == null || !Enabled.Value || (___m_nview != null && ___m_nview.IsValid());
    }
}
