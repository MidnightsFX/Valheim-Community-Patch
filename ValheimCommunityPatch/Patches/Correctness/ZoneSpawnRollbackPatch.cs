using System;
using System.Collections.Generic;
using HarmonyLib;
using SoftReferenceableAssets;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // An error part-way through ZoneSystem.SpawnZone leaves the zone ungenerated, so each retry adds its objects again.
    // Notes what SpawnZone creates and how a location or room prefab was set, and undoes both in finalizers when one throws.
    // A failed zone is generated again cleanly, and after three failures in a row it is retried once a minute.
    // Provenance: FiresFixes (incompletionists), ZoneSpawnTransaction.
    [PatchSide(Side.Both)]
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
                "When an error, usually another mod's, stops a new area, location or dungeon room being placed, " +
                "removes what a new area had placed so the retry does not add a second copy of everything, and stops " +
                "later copies of that location or room missing pieces.");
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

        // SpawnLocation keeps a background dungeon for cleanup only once Generate has returned, so one that throws would
        // stay in the scene with its rooms.
        [HarmonyPatch(typeof(DungeonGenerator), nameof(DungeonGenerator.Generate), typeof(int), typeof(ZoneSystem.SpawnMode))]
        internal static class GenerateHook {
            [HarmonyFinalizer]
            private static void Finalizer(DungeonGenerator __instance, ZoneSystem.SpawnMode mode, Exception __exception) {
                if (__exception == null || mode != ZoneSystem.SpawnMode.Ghost || _depth == 0) { return; }

                UnityEngine.Object.Destroy(__instance.gameObject);
            }
        }

        // SpawnLocation and PlaceRoom switch objects of the shared prefab off and move a custom interior, and set them
        // back only at the end. After an error, every later copy would be missing those objects. The references both
        // leave held stay so: a leaked one costs memory, one released twice crashes the game.
        [HarmonyPatch]
        internal static class PrefabHooks {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch(typeof(ZoneSystem), "SpawnLocation")]
            private static void SpawnLocationPrefix(ZoneSystem.ZoneLocation location, out PrefabState __state) =>
                __state = PrefabState.Of(location.m_prefab);

            [HarmonyFinalizer]
            [HarmonyPatch(typeof(ZoneSystem), "SpawnLocation")]
            private static void SpawnLocationFinalizer(PrefabState __state, Exception __exception) => __state?.Finish(__exception);

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            [HarmonyPatch(typeof(DungeonGenerator), "PlaceRoom",
                typeof(DungeonDB.RoomData), typeof(Vector3), typeof(Quaternion), typeof(RoomConnection), typeof(ZoneSystem.SpawnMode))]
            private static void PlaceRoomPrefix(DungeonDB.RoomData roomData, out PrefabState __state) =>
                __state = PrefabState.Of(roomData.m_prefab);

            [HarmonyFinalizer]
            [HarmonyPatch(typeof(DungeonGenerator), "PlaceRoom",
                typeof(DungeonDB.RoomData), typeof(Vector3), typeof(Quaternion), typeof(RoomConnection), typeof(ZoneSystem.SpawnMode))]
            private static void PlaceRoomFinalizer(PrefabState __state, Exception __exception) => __state?.Finish(__exception);
        }

        private sealed class PrefabState {
            // What a placement can change in a prefab. Finding it walks the whole prefab, a tenth of the time a Charred
            // Fortress takes to place, so it is done once for as long as the prefab stays loaded.
            private sealed class Parts {
                internal readonly List<GameObject> Switched = new List<GameObject>();
                internal readonly List<Transform> Moved = new List<Transform>();

                internal Parts(GameObject asset) {
                    HashSet<GameObject> switched = new HashSet<GameObject>();
                    foreach (ZNetView view in asset.GetComponentsInChildren<ZNetView>(true)) { switched.Add(view.gameObject); }
                    foreach (RandomSpawn spawn in asset.GetComponentsInChildren<RandomSpawn>(true)) {
                        switched.Add(spawn.gameObject);
                        switched.Add(spawn.m_OffObject);
                    }
                    foreach (RandomObject choice in asset.GetComponentsInChildren<RandomObject>(true)) {
                        switched.Add(choice.gameObject);
                        if (choice.m_objects == null) { continue; }

                        foreach (RandomObject.ObjectEntry entry in choice.m_objects) { switched.Add(entry?.m_object); }
                    }
                    foreach (GameObject part in switched) {
                        if (part != null) { Switched.Add(part); }
                    }

                    Moved.Add(asset.transform);
                    Location location = asset.GetComponent<Location>();
                    if (location == null) { return; }

                    if (location.m_interiorTransform != null) { Moved.Add(location.m_interiorTransform); }
                    if (location.m_generator != null) { Moved.Add(location.m_generator.transform); }
                }
            }

            private static readonly Dictionary<GameObject, Parts> Known = new Dictionary<GameObject, Parts>();
            private static readonly List<GameObject> Unloaded = new List<GameObject>();

            // Reused, as a dungeon places hundreds of rooms; a location's own state is still open around its rooms'.
            private static readonly Stack<PrefabState> Spare = new Stack<PrefabState>();

            private string _name;
            private Parts _parts;
            private readonly List<bool> _on = new List<bool>();
            private readonly List<Pose> _poses = new List<Pose>();

            /// <summary>Null when there is nothing to keep: the fix is off, or the prefab is not loaded yet.</summary>
            internal static PrefabState Of(SoftReference<GameObject> prefab) {
                if (Enabled == null || !Enabled.Value || !prefab.IsLoaded) { return null; }

                GameObject asset = prefab.Asset;
                if (asset == null) { return null; }

                PrefabState state = Spare.Count > 0 ? Spare.Pop() : new PrefabState();
                state.Record(asset);
                return state;
            }

            private static Parts PartsOf(GameObject asset) {
                if (Known.TryGetValue(asset, out Parts parts)) { return parts; }

                foreach (GameObject known in Known.Keys) {
                    if (known == null) { Unloaded.Add(known); }
                }
                foreach (GameObject unloaded in Unloaded) { Known.Remove(unloaded); }
                Unloaded.Clear();

                return Known[asset] = new Parts(asset);
            }

            private void Record(GameObject asset) {
                _name = asset.name;
                _parts = PartsOf(asset);
                foreach (GameObject part in _parts.Switched) { _on.Add(part != null && part.activeSelf); }
                foreach (Transform part in _parts.Moved) {
                    _poses.Add(part != null ? new Pose(part.localPosition, part.localRotation) : default);
                }
            }

            internal void Finish(Exception error) {
                if (error != null) { Restore(); }

                _parts = null;
                _on.Clear();
                _poses.Clear();
                Spare.Push(this);
            }

            private void Restore() {
                int changed = 0;
                for (int i = 0; i < _on.Count; i++) {
                    GameObject part = _parts.Switched[i];
                    if (part == null || part.activeSelf == _on[i]) { continue; }

                    part.SetActive(_on[i]);
                    changed++;
                }

                for (int i = 0; i < _poses.Count; i++) {
                    Transform part = _parts.Moved[i];
                    if (part == null) { continue; }

                    part.localPosition = _poses[i].position;
                    part.localRotation = _poses[i].rotation;
                }

                Logger.LogDebug($"Placing {_name} failed; switched {changed} object(s) of its prefab back.");
            }
        }
    }
}
