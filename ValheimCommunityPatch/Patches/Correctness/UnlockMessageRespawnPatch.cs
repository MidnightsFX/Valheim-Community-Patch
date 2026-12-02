using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // MessageHud.UpdateUnlockMsg posts its "new logs" summary through the local player, which is gone while a respawn loads, so it throws every frame until the new player spawns.
    // Prefixes UpdateUnlockMsg to hold the summary's count while there is no local player, and finalizes it to put the count back.
    // The error no longer repeats during a respawn, and the summary shows once the player is back.
    // Provenance: FiresFixes (incompletionists), UnlockMsgRespawnGuard.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(MessageHud))]
    internal static class UnlockMessageRespawnPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(UnlockMessageRespawnPatch),
                ValConfig.SectionCorrectness,
                "Fix Unlock Message Error On Death",
                true,
                "Stops an error repeating every frame while you respawn when new recipes or items were still being " +
                "announced, and shows their summary once you are back.");
        }

        // The dead player stays the local player until the respawn starts, ten seconds after death, and
        // there is none until the new one spawns, which takes seconds when the spawn point's area has to
        // load. The summary is posted once the queue empties, which can fall in that gap.
        [HarmonyPrefix]
        [HarmonyPatch("UpdateUnlockMsg")]
        private static void UpdateUnlockMsgPrefix(MessageHud __instance, out int __state) {
            __state = 0;
            if (Player.m_localPlayer != null || __instance.m_unlockMsgCount <= 0 || __instance.m_unlockMsgQueue.Count > 0) { return; }
            if (Enabled == null || !Enabled.Value) { return; }

            __state = __instance.m_unlockMsgCount;
            __instance.m_unlockMsgCount = 0;
        }

        [HarmonyFinalizer]
        [HarmonyPatch("UpdateUnlockMsg")]
        private static void UpdateUnlockMsgFinalizer(MessageHud __instance, int __state) {
            if (__state > 0) { __instance.m_unlockMsgCount += __state; }
        }
    }
}
