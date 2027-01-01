using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Idle Scene Sweep: ZNetScene.CreateDestroyObjects walks every loaded object 30 times a second, changed or not.
    // Prefixes CreateDestroyObjects to skip the pass while sector-store and Created hooks show nothing has changed.
    // Big bases stop spending frame time re-deriving the same answer; one full pass a second still runs.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZNetScene))]
    internal static class SceneIdleSkipPatch {
        // One full pass per second at the 30 Hz pass rate, for anything the hooks do not track.
        private const int HygieneInterval = 30;

        private static long _ringHash;
        private static long _createdVersion;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(SceneIdleSkipPatch));

        // The streamed area the hash filter tests against; valid from the first pass on, and
        // aligned to the pass before it runs so a mid-pass change always registers.
        private static bool _ringValid;
        private static StreamedArea _ring;
        private static bool _ringAliased;

        private static ZNetScene _snapshotScene;
        private static Vector2s _snapshotZone;
        private static long _snapshotRingHash;
        private static long _snapshotCreatedVersion;
        private static SimulationDistance _snapshotSimulationDistance;
        private static bool _idle;
        private static int _skipsSinceFullPass;

        private static Vector2s _zoneAtPrefix;
        private static long _ringHashAtPrefix;
        private static long _createdAtPrefix;
        private static bool _ranFullPass;

        // A missing hook means a whole class of scene change goes uncounted and the skip would
        // hide real work, so the answer gates the fix entirely.
        private static readonly HookHealth Hooks = new HookHealth(
            typeof(SceneIdleSkipPatch),
            "Scene idle skip",
            () => PatchHelper.HasHook(AccessTools.DeclaredMethod(typeof(ZDOMan), "AddToSector"), typeof(AddToSectorHook))
               && PatchHelper.HasHook(AccessTools.DeclaredMethod(typeof(ZDOMan), "RemoveFromSector"), typeof(RemoveFromSectorHook))
               && PatchHelper.HasHook(AccessTools.DeclaredPropertySetter(typeof(ZDO), nameof(ZDO.Created)), typeof(CreatedSetterHook)));

        // The change hooks run even while the fix is switched off, so the state is right when it is back on.

        // AddToSector and RemoveFromSector are the only writers of the sector stores. The XOR makes a move within one
        // band, or the sector bounce every ZDO-data packet does, cancel out, while an arrival, departure, spawn or
        // despawn changes the hash, and so does a move between bands, since only Distant objects load in the distant
        // one. _createdVersion counts the changes that bypass the sector stores.

        // AddToSector receives the new sector and RemoveFromSector the old one, so each firing is
        // filtered by the sector it actually touched. Both hand over a packed sector index and the
        // band test is in zone coordinates. Index 0 is not one zone but every zone outside the
        // +/-256 grid, so it counts, as a band of its own, exactly when the ring reaches past the
        // grid, which a dedicated server's always does.
        private static bool OnSectorTouched(ZDO zdo, ZoneSystem.SectorIndex sectorIndex) {
            int band = AliasedBand;
            if (_ringValid) {
                if (sectorIndex == ZoneSystem.SectorZero) {
                    if (!_ringAliased) { return false; }
                } else {
                    StreamBand streamed = _ring.BandOf(ZoneSystem.IndexToSector(sectorIndex.Sector));
                    if (streamed == StreamBand.Outside) { return false; }

                    band = (int)streamed;
                }
            }

            _ringHash ^= Scatter(zdo.m_uid, band);
            return true;
        }

        private const int AliasedBand = 0;

        // The XOR of raw consecutive ids cancels (4 ^ 5 ^ 6 ^ 7 == 0), and the objects of one
        // generated zone are numbered consecutively, so a batch of them arriving between two
        // passes could leave the hash unchanged. Each id is spread over 64 bits first, with the
        // SplitMix64 finalizer, and the band goes above the id's own 32 bits.
        private static long Scatter(ZDOID id, int band) {
            unchecked {
                ulong x = (ulong)id.UserID * 0x9E3779B97F4A7C15UL + id.ID + ((ulong)band << 32);
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                return (long)(x ^ (x >> 31));
            }
        }

        [HarmonyPatch(typeof(ZDOMan), "AddToSector")]
        internal static class AddToSectorHook {
            [HarmonyPostfix]
            private static void Postfix(ZDO zdo, ZoneSystem.SectorIndex sectorIndex) => OnSectorTouched(zdo, sectorIndex);
        }

        [HarmonyPatch(typeof(ZDOMan), "RemoveFromSector")]
        internal static class RemoveFromSectorHook {
            // A new portal is filed like any object and then moved to the portal store, which cancels
            // out in the hash although it has arrived.
            [HarmonyPostfix]
            private static void Postfix(ZDO zdo, ZoneSystem.SectorIndex sectorIndex) {
                if (!OnSectorTouched(zdo, sectorIndex)) { return; }

                Game game = Game.instance;
                if (!ReferenceEquals(game, null) && game.PortalPrefabHash.Contains(zdo.GetPrefab())) { _createdVersion++; }
            }
        }

        [HarmonyPatch(typeof(ZDO), nameof(ZDO.Created), MethodType.Setter)]
        internal static class CreatedSetterHook {
            [HarmonyPostfix]
            private static void Postfix() => _createdVersion++;
        }

        // Keep this a bool prefix that skips or runs the whole pass, so RemoveObjectsNrePatch and the other
        // sweep prefixes see a full pass exactly as vanilla would.
        [HarmonyPrefix]
        [HarmonyPatch("CreateDestroyObjects")]
        private static bool CreateDestroyObjectsPrefix(ZNetScene __instance) {
            _ranFullPass = false;
            if (ApiSwitch.Off || !Hooks.Healthy) { return true; }

            ZoneSystem zoneSystem = ZoneSystem.instance;
            ZNet znet = ZNet.instance;
            if (ReferenceEquals(zoneSystem, null) || ReferenceEquals(znet, null)) { return true; }

            Vector2s zone = ZoneSystem.GetZone(znet.GetReferencePosition());
            SimulationDistance simulationDistance = znet.GetSyncedSimulationDistance();
            bool canSkip = _idle
                && ReferenceEquals(__instance, _snapshotScene)
                && zone == _snapshotZone
                && _ringHash == _snapshotRingHash
                && _createdVersion == _snapshotCreatedVersion
                && simulationDistance.Equals(_snapshotSimulationDistance)
                && _skipsSinceFullPass < HygieneInterval;

            if (canSkip) {
                _skipsSinceFullPass++;
                return false;
            }

            // Cleared here and only re-armed by the postfix, so an exception mid-pass cannot
            // leave a stale armed skip.
            _idle = false;
            _zoneAtPrefix = zone;

            _ring = new StreamedArea(zone, simulationDistance, zoneSystem.m_zoneSize);

            // The square around the ring reaches past the grid, or onto the grid corner index 0
            // unpacks to, exactly when the game files one of its corners under index 0.
            int span = simulationDistance.TotalSimulationDistance;
            _ringAliased = ZoneSystem.SectorToIndex(zone.x - span, zone.y - span) == ZoneSystem.SectorZero
                || ZoneSystem.SectorToIndex(zone.x - span, zone.y + span) == ZoneSystem.SectorZero
                || ZoneSystem.SectorToIndex(zone.x + span, zone.y - span) == ZoneSystem.SectorZero
                || ZoneSystem.SectorToIndex(zone.x + span, zone.y + span) == ZoneSystem.SectorZero;
            _ringValid = true;

            _ringHashAtPrefix = _ringHash;
            _createdAtPrefix = _createdVersion;
            _skipsSinceFullPass = 0;
            _ranFullPass = true;
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch("CreateDestroyObjects")]
        private static void CreateDestroyObjectsPostfix(ZNetScene __instance) {
            if (!_ranFullPass) { return; }
            _ranFullPass = false;

            // The pass's own creations and removals bumped the counters, so a pass that did
            // anything fails this and the next pass runs full.
            bool versionQuiet = _ringHash == _ringHashAtPrefix && _createdVersion == _createdAtPrefix;

            // Counting pending candidates over tens of thousands of entries per pass while the
            // world streams in was measured at whole seconds of login time, so only look when
            // the answer can matter, and only as far as the first one.
            if (!versionQuiet) { return; }

            if (ZoneSystem.instance == null || !ZoneSystem.instance.IsActiveAreaLoaded()) { return; }

            // The lists as FindSectorObjects filled them for this pass, never the spawn queue
            // in m_tempCurrentObjects2: SpawnQueueCachePatch keeps that across passes, so between
            // its rebuilds it does not hold a ZDO that has arrived since.
            _idle = !HasPending(__instance, __instance.m_tempCurrentObjects)
                && !HasPending(__instance, __instance.m_tempCurrentDistantObjects);
            if (!_idle) { return; }

            _snapshotScene = __instance;
            _snapshotZone = _zoneAtPrefix;
            _snapshotRingHash = _ringHash;
            _snapshotCreatedVersion = _createdVersion;
            _snapshotSimulationDistance = ZNet.instance.GetSyncedSimulationDistance();
        }

        // An uncreated candidate whose prefab resolves. A permanently unresolvable ZDO (a removed
        // mod's object, which vanilla re-enumerates forever) must not hold the scene out of idle.
        private static bool HasPending(ZNetScene scene, List<ZDO> zdos) {
            for (int i = 0; i < zdos.Count; i++) {
                if (!zdos[i].Created && scene.GetPrefab(zdos[i].GetPrefab()) != null) { return true; }
            }

            return false;
        }
    }
}
