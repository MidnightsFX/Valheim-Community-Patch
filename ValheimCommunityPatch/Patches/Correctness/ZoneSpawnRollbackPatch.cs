using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // When an error stops ZoneSystem.SpawnZone part-way, the zone stays ungenerated and every retry places all of its objects again, into the save.
    // Prefixes SpawnZone to note the objects it creates, and finalizes it to remove them, its zone root and the location's placed mark when it throws.
    // A zone that fails to generate is generated again cleanly, and after three failures in a row it is retried once a minute instead of ten times a second.
    // Provenance: FiresFixes (incompletionists), ZoneSpawnTransaction.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZoneSystem))]
    internal static class ZoneSpawnRollbackPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(ZoneSpawnRollbackPatch),
                ValConfig.SectionCorrectness,
                "Fix Failed Zone Generation",
                true,
                "When an error, usually another mod's, stops a new area generating, removes what it had placed so " +
                "the retry does not add another copy of every tree, rock and building to the world.");
        }

        private const int FailuresBeforeBackoff = 3;
        private const float BackoffSeconds = 60f;

        // The ZDOs created while a generating spawn runs; each call owns the entries from its Start on.
        private static readonly List<ZDO> Created = new List<ZDO>();
        private static int _depth;

        private static readonly Dictionary<Vector2s, int> Failures = new Dictionary<Vector2s, int>();
        private static readonly Dictionary<Vector2s, float> RetryAt = new Dictionary<Vector2s, float>();

        internal struct SpawnState {
            internal bool Tracking;
            internal int Start;
            internal bool LocationUnplaced;
        }

        // First, so the objects other prefixes create are noted too. Returns false only while a zone
        // that keeps failing waits for its next try.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch("SpawnZone")]
        private static bool SpawnZonePrefix(ZoneSystem __instance, Vector2s zoneID, ZoneSystem.SpawnMode mode,
            ref GameObject root, ref bool __result, bool __runOriginal, out SpawnState __state) {
            __state = default;

            // Client mode only builds the ground; the server generates in Ghost and Full mode.
            if (!__runOriginal || mode == ZoneSystem.SpawnMode.Client || Enabled == null || !Enabled.Value
                || __instance.IsZoneGenerated(zoneID)) {
                return true;
            }

            if (RetryAt.Count > 0 && RetryAt.TryGetValue(zoneID, out float retryAt) && Time.unscaledTime < retryAt) {
                root = null;
                __result = false;
                return false;
            }

            __state.Tracking = true;
            __state.Start = Created.Count;
            __state.LocationUnplaced =
                __instance.m_locationInstances.TryGetValue(zoneID, out ZoneSystem.LocationInstance location) && !location.m_placed;
            _depth++;
            return true;
        }

        [HarmonyFinalizer]
        [HarmonyPatch("SpawnZone")]
        private static Exception SpawnZoneFinalizer(ZoneSystem __instance, Exception __exception, Vector2s zoneID,
            ZoneSystem.SpawnMode mode, ref GameObject root, ref bool __result, SpawnState __state) {
            if (!__state.Tracking) { return __exception; }

            _depth--;

            // An error after the zone was marked generated came from a later hook on a finished zone,
            // which a rollback would leave empty for good.
            if (__exception == null || __instance.IsZoneGenerated(zoneID)) {
                Created.RemoveRange(__state.Start, Created.Count - __state.Start);
                if (__exception == null && __result && Failures.Count > 0) {
                    Failures.Remove(zoneID);
                    RetryAt.Remove(zoneID);
                }
                return __exception;
            }

            int removed = RollBack(__instance, zoneID, ref root, __state);

            Failures.TryGetValue(zoneID, out int failures);
            Failures[zoneID] = ++failures;

            string zone = $"Generating zone {zoneID.x},{zoneID.y} ({mode})";
            if (failures == 1) {
                Logger.LogError($"{zone} failed; removed the {removed} object(s) it had placed, and it is generated again next time: {__exception}");
            } else if (failures < FailuresBeforeBackoff) {
                Logger.LogError($"{zone} failed again ({__exception.GetType().Name}: {__exception.Message}); removed {removed} object(s).");
            } else {
                RetryAt[zoneID] = Time.unscaledTime + BackoffSeconds;
                Logger.LogError(
                    $"{zone} failed {failures} times in a row ({__exception.GetType().Name}: {__exception.Message}); removed " +
                    $"{removed} object(s). It is retried once a minute until the cause in the first error is fixed.");
            }

            __result = false;
            return null;
        }

        private static int RollBack(ZoneSystem zoneSystem, Vector2s zoneID, ref GameObject root, SpawnState state) {
            // Vanilla clears these once the objects they apply to are placed, so an error in between
            // leaves them set: every later object would be a ghost, every later building piece damaged.
            ZNetView.FinishGhostInit();
            WearNTear.m_randomInitialDamage = false;

            int removed = 0;
            ZNetScene scene = ZNetScene.instance;
            for (int i = state.Start; i < Created.Count; i++) {
                ZDO zdo = Created[i];
                if (zdo == null || !zdo.IsValid()) { continue; }

                // Full mode objects are live instances; Ghost mode ones never joined the scene.
                ZNetView view = scene != null ? scene.FindInstance(zdo) : null;
                if (view != null) {
                    scene.Destroy(view.gameObject);
                } else {
                    ZDOMan.instance.DestroyZDO(zdo);
                }
                removed++;
            }
            Created.RemoveRange(state.Start, Created.Count - state.Start);

            foreach (GameObject spawned in zoneSystem.m_tempSpawnedObjects) {
                if (spawned != null) { UnityEngine.Object.Destroy(spawned); }
            }
            zoneSystem.m_tempSpawnedObjects.Clear();
            zoneSystem.m_tempClearAreas.Clear();

            if (root != null) {
                UnityEngine.Object.Destroy(root);
                root = null;
            }

            if (state.LocationUnplaced
                && zoneSystem.m_locationInstances.TryGetValue(zoneID, out ZoneSystem.LocationInstance location)
                && location.m_placed) {
                location.m_placed = false;
                zoneSystem.m_locationInstances[zoneID] = location;
            }

            return removed;
        }

        // Every new ZDO comes through this overload: an object's through the public one, a peer's directly.
        [HarmonyPatch(typeof(ZDOMan), "CreateNewZDO", typeof(ZDOID), typeof(Vector3), typeof(int))]
        internal static class CreateNewZdoHook {
            [HarmonyPostfix]
            private static void Postfix(ZDO __result) {
                if (_depth > 0 && __result != null) { Created.Add(__result); }
            }
        }
    }
}
