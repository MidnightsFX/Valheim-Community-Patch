using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // EnvMan advances the sleep skip by one physics step per frame, so below 50 FPS the night skip runs slower and takes longer than its 12 seconds.
    // Prefixes EnvMan.UpdateTimeSkip to pass the physics time since its previous call instead of a single step.
    // The night skip after sleeping takes 12 seconds at any frame rate.
    // Provenance: FiresFixes (incompletionists), SleepTimeSkipFix.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(EnvMan))]
    internal static class SleepSkipFrameRatePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(SleepSkipFrameRatePatch),
                ValConfig.SectionCorrectness,
                "Fix Slow Sleep Skip",
                true,
                "Makes the skip to morning after sleeping take its usual 12 seconds on a server or host running below " +
                "50 frames a second, instead of up to several times as long.");
        }

        private const double NotSkipping = -1;

        private static double _lastFixedTime = NotSkipping;

        // FixedUpdate passes Time.fixedDeltaTime but runs this at most once a frame, so every physics
        // step after a frame's first is lost. Physics time, unlike real time, stops while the game is
        // paused, as the skip does in vanilla.
        [HarmonyPrefix]
        [HarmonyPatch("UpdateTimeSkip")]
        private static void UpdateTimeSkipPrefix(EnvMan __instance, ref float dt) {
            if (Enabled == null || !Enabled.Value || !__instance.IsTimeSkipping()) {
                _lastFixedTime = NotSkipping;
                return;
            }

            // A float clock is too coarse after a few days of server uptime.
            double now = Time.fixedTimeAsDouble;
            if (_lastFixedTime != NotSkipping && now > _lastFixedTime) {
                dt = (float)(now - _lastFixedTime);
            }
            _lastFixedTime = now;
        }
    }
}
