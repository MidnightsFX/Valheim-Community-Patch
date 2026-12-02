using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // The male and female armor stands list a pose effect with no prefab, so changing pose throws before the pose is saved or sent.
    // Prefixes ArmorStand.Awake to drop the effect entries that have no prefab from that stand's own effect list.
    // Armor stand poses are saved and shown to other players, and changing pose or placing an item no longer logs an error.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(ArmorStand))]
    internal static class ArmorStandPosePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(ArmorStandPosePatch),
                ValConfig.SectionCorrectness,
                "Fix Armor Stand Poses",
                true,
                "Makes the pose chosen on an armor stand stay after a relog and show for other players.");
        }

        // EffectList.Create instantiates every enabled entry, and Instantiate(null) throws. SetPose
        // creates the effect before the owner writes the pose, and the routed RPC runs the local
        // handler before it sends, so the throw also stops the pose reaching anyone else.
        // Each placed stand has its own copy of the list, so the prefab is left alone.
        [HarmonyPrefix]
        [HarmonyPatch("Awake")]
        private static void AwakePrefix(ArmorStand __instance) {
            if (Enabled == null || !Enabled.Value) { return; }

            EffectList.EffectData[] effects = __instance.m_effects?.m_effectPrefabs;
            if (effects == null) { return; }

            int kept = 0;
            foreach (EffectList.EffectData effect in effects) {
                if (effect != null && effect.m_prefab != null) { kept++; }
            }
            if (kept == effects.Length) { return; }

            EffectList.EffectData[] remaining = new EffectList.EffectData[kept];
            int next = 0;
            foreach (EffectList.EffectData effect in effects) {
                if (effect != null && effect.m_prefab != null) { remaining[next++] = effect; }
            }
            __instance.m_effects.m_effectPrefabs = remaining;

            if (Logger.DebugEnabled) {
                Logger.LogDebug(
                    $"Armor stand '{__instance.name}': dropped {effects.Length - kept} pose effect(s) with no prefab.");
            }
        }
    }
}
