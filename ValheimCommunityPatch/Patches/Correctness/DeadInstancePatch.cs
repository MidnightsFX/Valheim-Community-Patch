using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // A ZDO marked created whose object is dead or gone is never created again, hanging loading screens near it.
    // ZNetView.OnDestroy (via TeardownHooks) and an IsAreaReady postfix unregister such a ZDO as an unload would.
    // A teleport, dungeon exit or respawn next to it finishes, and a load still stuck logs what it is waiting for.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZNetScene))]
    internal static class DeadInstancePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(DeadInstancePatch),
                ValConfig.SectionCorrectness,
                "Fix Loading Screen Hang",
                true,
                "Unregisters networked objects destroyed without the game being told, most often an Infested " +
                "Mine treasure pile's effect, so loading screens near them no longer wait forever, and logs what " +
                "a loading screen that will not end is waiting for.");
        }

        // Only while IsAreaReady keeps answering no; the scan is one lookup and one native
        // alive-check per created object in the area.
        private const float ScanIntervalSeconds = 1f;

        private static float _nextScan;

        // Longer than a healthy load takes. The line repeats, so a slow load shows as a changing
        // answer and a stuck one as the same answer every time.
        private const float StallLogSeconds = 30f;

        private static Vector2s _waitZone;
        private static float _lastWait = float.MinValue;
        private static float _waitStarted;
        private static float _nextStallLog;

        /// <summary>
        /// Called from TeardownHooks for every destroyed ZNetView. Every vanilla removal
        /// path has already detached the ZDO by now, so only a view destroyed some other way gets
        /// past the first check. The usual one is vfx_coin_pile_destroyed's child vfx_Place_bed,
        /// which has its own ZNetView and dies with its parent when another player's pick of an
        /// Infested Mine treasure pile destroys it over the network.
        /// </summary>
        internal static void OnViewDestroyed(ZNetView view) {
            ZDO zdo = view.m_zdo;
            if (zdo == null) { return; }
            if (Enabled == null || !Enabled.Value) { return; }

            ZNetScene scene = ZNetScene.instance;
            if (ReferenceEquals(scene, null)) { return; }

            // Not the registered instance: a replacement view already took the ZDO over.
            if (!scene.m_instances.TryGetValue(zdo, out ZNetView registered) || !ReferenceEquals(registered, view)) { return; }

            if (Logger.DebugEnabled) {
                Logger.LogDebug(
                    $"{view.gameObject.name} at {zdo.GetPosition()} was destroyed without the scene " +
                    "being told; unregistered it.");
            }

            Unregister(scene, zdo);
        }

        // IsAreaReady counts a dead view as not yet loaded, and Player.UpdateTeleport waits on it
        // with no timeout.
        [HarmonyPostfix]
        [HarmonyPatch(nameof(ZNetScene.IsAreaReady))]
        private static void IsAreaReadyPostfix(ZNetScene __instance, Vector3 point, bool __result) {
            if (__result) { return; }
            if (Enabled == null || !Enabled.Value) { return; }

            float now = Time.unscaledTime;
            if (now < _nextScan) { return; }
            _nextScan = now + ScanIntervalSeconds;

            // Vanilla only fills its area list once the zone has passed the load check; before
            // that the answer is the zone, not an object.
            ZoneSystem zoneSystem = ZoneSystem.instance;
            if (ReferenceEquals(zoneSystem, null)) { return; }

            Vector2s zone = ZoneSystem.GetZone(point);
            if (zoneSystem.IsZoneLoaded(zone)) { RecoverLost(__instance); }

            // Other mods ask about areas no loading screen is waiting for.
            if (RunMode.InLoadingScreen()) { LogStall(__instance, zoneSystem, zone, now); }
        }

        private static void RecoverLost(ZNetScene scene) {
            List<ZDO> area = scene.m_tempCurrentObjects;
            for (int i = 0; i < area.Count; i++) {
                ZDO zdo = area[i];

                // An uncreated ZDO is simply still queued; CreateObjects gets to it.
                if (!zdo.Created) { continue; }

                // With no entry at all it may be one Unregister retired this frame, gone by the next.
                if (scene.m_instances.TryGetValue(zdo, out ZNetView view)
                    ? (bool)view
                    : ZDOMan.instance.m_destroySendList.Contains(zdo.m_uid)) { continue; }

                Logger.LogWarning(
                    $"Loading was waiting on {PrefabName(scene, zdo)} at {zdo.GetPosition()}, whose object was " +
                    "destroyed without the game being told, so it would never have finished. Unregistered it.");

                Unregister(scene, zdo);
            }
        }

        private static string PrefabName(ZNetScene scene, ZDO zdo) {
            GameObject prefab = scene.GetPrefab(zdo.GetPrefab());
            return prefab != null ? prefab.name : zdo.GetPrefab().ToString();
        }

        // Nothing in the game limits or logs this wait, so a report of an endless loading screen
        // would otherwise say nothing about its cause.
        private static void LogStall(ZNetScene scene, ZoneSystem zoneSystem, Vector2s zone, float now) {
            // A new world still placing its locations shows its own progress bar; clients never set the flag.
            if (ZNet.instance.IsServer() && !zoneSystem.LocationsGenerated) { return; }

            // Asked every physics step while waiting, so a gap means a new wait.
            if (zone != _waitZone || now - _lastWait > 2f * ScanIntervalSeconds) {
                _waitZone = zone;
                _waitStarted = now;
                _nextStallLog = now + StallLogSeconds;
            }

            _lastWait = now;
            if (now < _nextStallLog) { return; }
            _nextStallLog = now + StallLogSeconds;

            Logger.LogWarning(
                $"Loading zone {zone.x},{zone.y} has taken {now - _waitStarted:0} s so far, waiting for " +
                $"{WaitingFor(scene, zoneSystem, zone)}.");
        }

        private static string WaitingFor(ZNetScene scene, ZoneSystem zoneSystem, Vector2s zone) {
            // No object is created until every zone in the near area has its ground.
            SimulationDistance distance = zoneSystem.m_simulationDistance;
            int radius = distance.NearSimulationDistance;
            int missing = 0;
            string location = null;
            for (int y = zone.y - radius; y <= zone.y + radius; y++) {
                for (int x = zone.x - radius; x <= zone.x + radius; x++) {
                    Vector2s near = new Vector2s(x, y);
                    if (zoneSystem.m_zones.ContainsKey(near)) { continue; }
                    if (!distance.IsClassic && !zoneSystem.ZonesWithinRadius(zone, near, radius)) { continue; }

                    missing++;
                    if (zoneSystem.m_locationInstances.TryGetValue(near, out ZoneSystem.LocationInstance placed) && !placed.m_placed) {
                        location = placed.m_location.m_prefabName;
                    }
                }
            }

            if (missing > 0) {
                return $"the ground of {missing} zone(s)" + (location != null ? $", one of them for {location}" : string.Empty);
            }

            if (zoneSystem.m_loadingObjectsInZones.TryGetValue(zone, out List<ZDO> loading)) {
                return StillLoading(scene, zoneSystem, loading);
            }

            List<ZDO> waiting = scene.m_tempCurrentObjects.FindAll(
                zdo => scene.IsPrefabZDOValid(zdo) && !scene.m_instances.ContainsKey(zdo));
            if (waiting.Count == 0) { return "nothing the game itself tracks, so another mod is holding it"; }

            string objects = $"{waiting.Count} object(s), the first a {PrefabName(scene, waiting[0])} at {waiting[0].GetPosition()}";

            // Objects are not created in a zone, here a neighboring one, while a location or dungeon in it is loading.
            List<ZDO> holding = waiting
                .Where(zdo => !zoneSystem.IsZoneReadyForType(zdo.GetSector(), zdo.Type))
                .Select(zdo => zdo.GetSector())
                .Distinct()
                .SelectMany(sector => zoneSystem.m_loadingObjectsInZones[sector])
                .ToList();
            return holding.Count == 0 ? objects : $"{StillLoading(scene, zoneSystem, holding)}, which holds back {objects}";
        }

        private static string StillLoading(ZNetScene scene, ZoneSystem zoneSystem, List<ZDO> loading) =>
            string.Join(", ", loading.Select(zdo => {
                // Every location is the same LocationProxy prefab; only its ZDO says which one.
                ZoneSystem.ZoneLocation location = zoneSystem.GetLocation(zdo.GetInt(ZDOVars.s_location));
                Vector2s zone = zdo.GetSector();
                return (location != null ? $"the location {location.m_prefabName}" : $"the rooms of {PrefabName(scene, zdo)}") +
                       $" in zone {zone.x},{zone.y}";
            }));

        /// <summary>
        /// ZNetScene.RemoveObjects' sequence for one instance, minus destroying the GameObject,
        /// which is already gone or the caller's to destroy.
        /// </summary>
        internal static void Unregister(ZNetScene scene, ZDO zdo) {
            if (scene.m_instances.TryGetValue(zdo, out ZNetView view)) {
                scene.m_instances.Remove(zdo);
                if (!ReferenceEquals(view, null) && ReferenceEquals(view.m_zdo, zdo)) { view.m_zdo = null; }
            }

            // Ours and non-persistent: retired. DestroyZDO only queues it until the next
            // ZDOMan.Update, so Created stays set to keep the scene from rebuilding it for that
            // frame; returning it to the pool clears the flag.
            ZDOMan zdoMan = ZDOMan.instance;
            if (!zdo.Persistent && zdo.IsOwner() && !ReferenceEquals(zdoMan, null)) {
                zdoMan.DestroyZDO(zdo);
                return;
            }

            // Otherwise the ZDO outlives its object, as on unload, and CreateObjects rebuilds it.
            zdo.Created = false;
        }
    }
}
