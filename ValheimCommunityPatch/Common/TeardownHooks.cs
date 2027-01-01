using HarmonyLib;
using ValheimCommunityPatch.Patches.Correctness;
using ValheimCommunityPatch.Patches.Performance;
using ValheimCommunityPatch.Patches.Terrain;

#pragma warning disable IDE0130
namespace ValheimCommunityPatch {
#pragma warning restore IDE0130

    // One OnDestroy postfix each for ZNetView and WearNTear, handing the destroyed object to every registry
    // that tracks it.
    [PatchSide(Side.Both)]
    internal static class TeardownHooks {
        // Registries on this path key on GetInstanceID(), resolved once here, not on the object, whose
        // Equals is a native call on every probe. Unity may reuse an id once its object is gone, so each
        // registry removes its entry in these postfixes and clears on ZNetScene.Shutdown. GetInstanceID()
        // is native too, so the int key only pays where one id serves many probes; measure before using
        // it on a single-probe read path.
        [HarmonyPatch(typeof(ZNetView))]
        internal static class ViewHook {
            [HarmonyPostfix]
            [HarmonyPatch("OnDestroy")]
            private static void OnDestroyPostfix(ZNetView __instance) {
                SectorInstanceIndexPatch.Unindex(__instance);
                DeadInstancePatch.OnViewDestroyed(__instance);
            }
        }

        [HarmonyPatch(typeof(WearNTear))]
        internal static class PieceHook {
            [HarmonyPostfix]
            [HarmonyPatch("OnDestroy")]
            private static void OnDestroyPostfix(WearNTear __instance) {
                int id = __instance.GetInstanceID();

                SupportSleepPatch.OnPieceDestroyed(__instance, id);
                WearSupportLookupPatch.OnPieceDestroyed(id);
                WearCacheEventPatch.OnPieceDestroyed(__instance, id);
                PieceRenderBatchPatch.OnPieceDestroyed(id);
            }
        }

        // For fixes that only hold on to objects or timers of the world being left.
        [HarmonyPatch(typeof(ZNetScene))]
        internal static class WorldHook {
            [HarmonyPostfix]
            [HarmonyPatch(nameof(ZNetScene.Shutdown))]
            private static void ShutdownPostfix() {
                PaintSpreadOncePatch.OnWorldClosed();
                CreatureCrowdPatch.OnWorldClosed();
                MisterCachePatch.OnWorldClosed();
                ContainerGridAlignmentPatch.OnWorldClosed();
                KallAspectPhasePatch.OnWorldClosed();
                UnkillableCreaturePatch.OnWorldClosed();
                SnapPointSearchPatch.OnWorldClosed();
            }
        }
    }
}
