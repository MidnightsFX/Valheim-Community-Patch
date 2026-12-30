using System.Collections;
using HarmonyLib;
using SoftReferenceableAssets;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // While the game blocks on one asset bundle, another whose unload finishes then is not reopened, even if wanted again.
    // Prefixes BundleLoader.OnUnloadAsyncCompleted to note such a bundle and open it on the next frame.
    // A location or dungeon room is no longer missing for good, with loading screens near it waiting forever.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(BundleLoader), "OnUnloadAsyncCompleted", typeof(AsyncOperation))]
    internal static class LostBundleLoadPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(LostBundleLoadPatch),
                ValConfig.SectionCorrectness,
                "Fix Lost Asset Loads",
                true,
                "Loads a location or dungeon room the game lost track of while it was loading another, so it " +
                "no longer stays missing with loading screens near it never ending.");
        }

        [HarmonyPrefix]
        private static void Prefix(AsyncOperation unloadOperation) {
            if (BundleLoader.s_tickOnAsyncOperationComplete || Enabled == null || !Enabled.Value) { return; }
            if (!BundleLoader.s_operationToLoaderIndex.TryGetValue(unloadOperation, out int index)) { return; }

            AssetBundleLoader loader = AssetBundleLoader.Instance;
            if (!loader.m_bundleLoaders[index].m_shouldBeLoaded || loader.m_updaterObject == null) { return; }

            // Not now: this may be the bundle being waited for, which its caller opens right after.
            loader.m_updaterObject.StartCoroutine(ReopenNextFrame(index));
        }

        private static IEnumerator ReopenNextFrame(int index) {
            yield return null;
            Reopen(ref AssetBundleLoader.Instance.m_bundleLoaders[index]);
        }

        private static void Reopen(ref BundleLoader bundle) {
            if (!bundle.m_shouldBeLoaded || bundle.LoadStatus != LoadStatus.NotLoaded) { return; }

            if (Logger.DebugEnabled) { Logger.LogDebug($"Asset bundle {bundle.m_bundleName} was wanted but left closed; opening it."); }
            bundle.LoadAsync();
        }
    }
}
