using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Mist Query Overhead: Mistlands mist checks scan every mister and demister with native reads, per particle.
    // Prefixes Mister and ParticleMist queries to read zone-bucketed snapshots, and heightmaps instead of raycasts.
    // Mist in the Mistlands costs far less per frame, and the random draws everything downstream sees are unchanged.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(Mister))]
    internal static class MisterCachePatch {
        private struct MisterSnap {
            public Mister m_mister;
            public Vector3 m_pos;
            public float m_radius;
            public float m_height;
        }

        private struct DemisterSnap {
            public Demister m_demister;
            public Vector3 m_pos;
            public float m_endRange;
        }

        // Covers every radius argument vanilla passes; a larger one falls back to the full snapshot.
        private const float BucketMargin = 64f;
        // Reach past which a mister is checked by every lookup rather than filed under each zone it covers: only a
        // mod's is this large, and one covering the world would fill tens of thousands of zones.
        private const float MaxBucketReach = 512f;
        private const int SafetyRefreshFrames = 300;

        // Grow-only arrays with live counts, so steady state allocates nothing.
        private static MisterSnap[] Misters = new MisterSnap[64];
        private static int MisterCount;
        private static DemisterSnap[] Demisters = new DemisterSnap[64];
        private static int DemisterCount;

        private static readonly Dictionary<Vector2s, List<int>> MisterBuckets = new Dictionary<Vector2s, List<int>>();
        private static readonly Stack<List<int>> BucketPool = new Stack<List<int>>();
        private static readonly List<int> Large = new List<int>();

        private static bool _mistersDirty = true;
        private static int _misterRebuildFrame = int.MinValue;
        private static int _demisterSnapFrame = -1;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(MisterCachePatch));

        [HarmonyPostfix]
        [HarmonyPatch("OnEnable")]
        private static void OnEnablePostfix() => _mistersDirty = true;

        [HarmonyPostfix]
        [HarmonyPatch("OnDisable")]
        private static void OnDisablePostfix() => _mistersDirty = true;

        // Misters never move, so the snapshot rebuilds only when one is enabled or disabled, plus a slow
        // safety refresh.
        private static void EnsureMisters() {
            int frame = Time.frameCount;
            if (!_mistersDirty && frame - _misterRebuildFrame < SafetyRefreshFrames) { return; }
            _mistersDirty = false;
            _misterRebuildFrame = frame;

            List<Mister> misters = Mister.GetMisters();
            if (Misters.Length < misters.Count) { Misters = new MisterSnap[Mathf.NextPowerOfTwo(misters.Count)]; }
            MisterCount = misters.Count;

            foreach (KeyValuePair<Vector2s, List<int>> bucket in MisterBuckets) {
                bucket.Value.Clear();
                BucketPool.Push(bucket.Value);
            }
            MisterBuckets.Clear();
            Large.Clear();

            for (int i = 0; i < misters.Count; i++) {
                Mister m = misters[i];
                Vector3 pos = m.transform.position;
                Misters[i] = new MisterSnap {
                    m_mister = m,
                    m_pos = pos,
                    m_radius = m.m_radius,
                    m_height = m.m_height,
                };

                // Insert into every zone the mister's circle plus the query margin overlaps, so a
                // lookup only ever needs the bucket of its own zone.
                float reach = m.m_radius + BucketMargin;
                if (reach > MaxBucketReach) {
                    Large.Add(i);
                    continue;
                }

                Vector2s min = ZoneSystem.GetZone(new Vector3(pos.x - reach, 0f, pos.z - reach));
                Vector2s max = ZoneSystem.GetZone(new Vector3(pos.x + reach, 0f, pos.z + reach));
                for (int zx = min.x; zx <= max.x; zx++) {
                    for (int zy = min.y; zy <= max.y; zy++) {
                        Vector2s key = new Vector2s(zx, zy);
                        if (!MisterBuckets.TryGetValue(key, out List<int> bucket)) {
                            bucket = BucketPool.Count > 0 ? BucketPool.Pop() : new List<int>();
                            MisterBuckets.Add(key, bucket);
                        }

                        bucket.Add(i);
                    }
                }
            }
        }

        internal static void OnWorldClosed() {
            Array.Clear(Misters, 0, Misters.Length);
            Array.Clear(Demisters, 0, Demisters.Length);
            MisterCount = 0;
            DemisterCount = 0;
            MisterBuckets.Clear();
            Large.Clear();
            _mistersDirty = true;
            _demisterSnapFrame = -1;
        }

        private static int CandidateCount(Vector3 p, out List<int> bucket) {
            MisterBuckets.TryGetValue(ZoneSystem.GetZone(p), out bucket);
            return (bucket != null ? bucket.Count : 0) + Large.Count;
        }

        private static int Candidate(List<int> bucket, int i) {
            int filed = bucket != null ? bucket.Count : 0;
            return i < filed ? bucket[i] : Large[i - filed];
        }

        // Demisters move (carried torches, ships), so theirs is taken once per frame.
        private static void EnsureDemisters() {
            int frame = Time.frameCount;
            if (frame == _demisterSnapFrame) { return; }
            _demisterSnapFrame = frame;

            List<Demister> demisters = Demister.GetDemisters();
            if (Demisters.Length < demisters.Count) { Demisters = new DemisterSnap[Mathf.NextPowerOfTwo(demisters.Count)]; }
            DemisterCount = demisters.Count;
            for (int i = 0; i < demisters.Count; i++) {
                Demister d = demisters[i];
                ParticleSystemForceField field = d.m_forceField;
                Demisters[i] = new DemisterSnap {
                    m_demister = d,
                    m_pos = d.transform.position,
                    // Vanilla would throw on a demister with no force field; range 0 keeps it out instead.
                    m_endRange = field != null ? field.endRange : 0f,
                };
            }
        }

        // The comparisons mirror vanilla's. ComfyMods' Dramamist patches different methods and composes
        // with these.
        [HarmonyPrefix]
        [HarmonyPatch(nameof(Mister.InsideMister))]
        private static bool InsideMisterPrefix(Vector3 p, float radius, ref bool __result) {
            if (ApiSwitch.Off) { return true; }

            EnsureMisters();
            __result = false;

            if (radius > BucketMargin) {
                for (int i = 0; i < MisterCount; i++) {
                    ref MisterSnap snap = ref Misters[i];
                    if (Vector3.Distance(snap.m_pos, p) < snap.m_radius + radius && p.y - radius < snap.m_pos.y + snap.m_height) {
                        __result = true;
                        break;
                    }
                }

                return false;
            }

            int count = CandidateCount(p, out List<int> bucket);
            for (int c = 0; c < count; c++) {
                ref MisterSnap snap = ref Misters[Candidate(bucket, c)];
                if (Vector3.Distance(snap.m_pos, p) < snap.m_radius + radius && p.y - radius < snap.m_pos.y + snap.m_height) {
                    __result = true;
                    break;
                }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(Mister.IsInsideOtherMister))]
        private static bool IsInsideOtherMisterPrefix(Vector3 p, Mister ignore, ref bool __result) {
            if (ApiSwitch.Off) { return true; }

            EnsureMisters();
            __result = false;

            int count = CandidateCount(p, out List<int> bucket);
            for (int c = 0; c < count; c++) {
                ref MisterSnap snap = ref Misters[Candidate(bucket, c)];
                if (ReferenceEquals(snap.m_mister, ignore)) { continue; }

                if (Vector3.Distance(p, snap.m_pos) < snap.m_radius && p.y < snap.m_pos.y + snap.m_height) {
                    __result = true;
                    break;
                }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(Mister.IsCompletelyInsideOtherMister))]
        private static bool IsCompletelyInsideOtherMisterPrefix(Mister __instance, float thickness, ref bool __result) {
            if (ApiSwitch.Off) { return true; }

            EnsureMisters();

            // Any qualifying larger mister strictly contains this position, so its circle overlaps
            // this position's zone and the lookup cannot miss it.
            Vector3 position = __instance.transform.position;
            float radius = __instance.m_radius;
            float height = __instance.m_height;

            __result = false;
            int count = CandidateCount(position, out List<int> bucket);
            for (int c = 0; c < count; c++) {
                ref MisterSnap snap = ref Misters[Candidate(bucket, c)];
                if (ReferenceEquals(snap.m_mister, __instance)) { continue; }

                if (Vector3.Distance(position, snap.m_pos) + radius + thickness < snap.m_radius
                    && position.y + height < snap.m_pos.y + snap.m_height) {
                    __result = true;
                    break;
                }
            }

            return false;
        }

        [HarmonyPatch(typeof(ParticleMist))]
        internal static class DemisterQueryHooks {
            // Vanilla's fields list is rebuilt every tick from the same registry the snapshot
            // reads; its distance sort only changes early-exit order of an any-test.
            [HarmonyPrefix]
            [HarmonyPatch("IsInsideOtherDemister")]
            private static bool IsInsideOtherDemisterPrefix(
                List<Demister> fields, Vector3 p, float radius, Demister ignore, ref bool __result) {
                if (ApiSwitch.Off) { return true; }

                EnsureDemisters();
                __result = false;
                for (int i = 0; i < DemisterCount; i++) {
                    ref DemisterSnap snap = ref Demisters[i];
                    if (ReferenceEquals(snap.m_demister, ignore)) { continue; }

                    if (Vector3.Distance(snap.m_pos, p) + radius < snap.m_endRange) {
                        __result = true;
                        break;
                    }
                }

                return false;
            }

            [HarmonyPrefix]
            [HarmonyPatch("InsideDemister")]
            private static bool InsideDemisterPrefix(Vector3 p, ref bool __result) {
                if (ApiSwitch.Off) { return true; }

                EnsureDemisters();
                __result = false;
                for (int i = 0; i < DemisterCount; i++) {
                    ref DemisterSnap snap = ref Demisters[i];
                    if (Vector3.Distance(snap.m_pos, p) < snap.m_endRange) {
                        __result = true;
                        break;
                    }
                }

                return false;
            }

            // Vanilla's 20 ground probes, answered from heightmap data. The Random draws are
            // replicated exactly so everything downstream sees an unchanged sequence.
            [HarmonyPrefix]
            [HarmonyPatch("FindMaxMistAlltitude")]
            private static bool FindMaxMistAlltitudePrefix(
                ParticleMist __instance, float testRange, out float minMistHeight, out float maxMistHeight) {
                if (ApiSwitch.Off) {
                    minMistHeight = 0f;
                    maxMistHeight = 0f;
                    return true;
                }

                Vector3 position = __instance.transform.position;
                float sum = 0f;
                minMistHeight = 99999f;
                for (int i = 0; i < 20; i++) {
                    Vector2 circle = UnityEngine.Random.insideUnitCircle;
                    Vector3 probe = position + new Vector3(circle.x, 0f, circle.y) * testRange;
                    float ground = GroundHeight(probe);
                    sum += ground;
                    if (ground < minMistHeight) { minMistHeight = ground; }
                }

                maxMistHeight = sum / 20f + __instance.m_maxMistAltitude;
                return false;
            }

            // ZoneSystem.GetGroundHeight returns p.y when its ray misses; every fallback mirrors that.
            private static float GroundHeight(Vector3 probe) {
                if (!HeightmapLookupPatch.TryGetCached(probe, out Heightmap hmap, out Vector3 origin)) {
                    return ZoneSystem.instance != null ? ZoneSystem.instance.GetGroundHeight(probe) : probe.y;
                }

                if (hmap == null) { return probe.y; }

                return HeightmapSampling.TryGetHeight(hmap, origin, probe, out float height) ? height : probe.y;
            }
        }
    }
}
