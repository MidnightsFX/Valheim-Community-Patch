using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Repeated Physics Syncs: each body another player owns that moves re-syncs every changed transform to PhysX.
    // Transpiles ZSyncTransform.SyncPosition to defer Physics.SyncTransforms to one call after the ZSyncTransform loop.
    // Clients near many moving creatures, fish or items owned by another player spend less of each physics step syncing.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class PhysicsSyncBatchPatch {
        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(PhysicsSyncBatchPatch));

        private static readonly MethodInfo SyncTransformsMethod =
            AccessTools.DeclaredMethod(typeof(Physics), nameof(Physics.SyncTransforms));

        private static bool _inLoop;
        private static bool _pending;

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches. One call is on the parented path, one on
        // the world path.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(ZSyncTransform), "SyncPosition")]
        private static IEnumerable<CodeInstruction> SyncPositionTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions,
                SyncTransformsMethod,
                AccessTools.DeclaredMethod(typeof(PhysicsSyncBatchPatch), nameof(SyncTransforms)),
                "ZSyncTransform.SyncPosition",
                expected: 2,
                patched: original,
                fix: typeof(PhysicsSyncBatchPatch));

        // No update in the loop asks the physics scene about another object, so one sync after the loop
        // gives the scripts that follow it, creature ground checks among them, the scene vanilla gave them.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MonoUpdatersExtra), nameof(MonoUpdatersExtra.CustomFixedUpdate))]
        private static void LoopPrefix(List<IMonoUpdater> source) {
            _inLoop = ReferenceEquals(source, ZSyncTransform.Instances) && !ApiSwitch.Off;
        }

        // A finalizer, so the sync still happens when an update in the loop throws.
        [HarmonyFinalizer]
        [HarmonyPatch(typeof(MonoUpdatersExtra), nameof(MonoUpdatersExtra.CustomFixedUpdate))]
        private static void LoopFinalizer() {
            _inLoop = false;
            if (!_pending) { return; }

            _pending = false;
            Physics.SyncTransforms();
        }

        // Stands in for SyncPosition's Physics.SyncTransforms(); outside the loop it syncs at once.
        private static void SyncTransforms() {
            if (_inLoop) {
                _pending = true;
                return;
            }

            Physics.SyncTransforms();
        }
    }
}
