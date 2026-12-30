using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Idle Support Checks: UpdateSupport re-validates every piece's support cache each visit, costly in big bases.
    // A prefix skips UpdateSupport until ClearCachedSupport or a neighbor's arrival, death or support change wakes it.
    // Large bases stop spending their wear updates re-proving support that has not changed.
    //
    // Fix Idle Wear Visits: WearNTearUpdater runs every loaded piece's UpdateWear even when none of its inputs changed.
    // A prefix on UpdateWear skips the visit while support sleeps and every wear input is quiet (WearBlockReason).
    // Idle pieces in a large base cost almost nothing per sweep.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(WearNTear))]
    internal static class SupportSleepPatch {
        internal static ConfigEntry<bool> Verify;
        internal static ConfigEntry<bool> WearVerify;
        internal static ConfigEntry<float> WakeEpsilon;
        internal static ConfigEntry<int> QuietBackoff;
        internal static ConfigEntry<bool> WakeStats;

        internal static void BindConfig() {
            Verify = ValConfig.BindServerConfig(
                ValConfig.SectionDebug,
                "Verify Support Sleep",
                false,
                "Diagnostic. Runs the vanilla support check on every visit and logs any piece predicted " +
                "quiet whose support changed; costs everything 'Fix Idle Support Checks' saves.",
                advanced: true);

            WearVerify = ValConfig.BindServerConfig(
                ValConfig.SectionDebug,
                "Verify Wear Sleep",
                false,
                "Diagnostic. Runs every wear visit and logs any piece predicted quiet whose support, health " +
                "or wetness changed; costs everything 'Fix Idle Wear Visits' saves.",
                advanced: true);

            WakeEpsilon = ValConfig.BindServerConfig(
                ValConfig.SectionPerformance,
                "Support Change Threshold",
                0.01f,
                "How far a piece's support must move, in support points, before its neighbors re-check " +
                "theirs; the default is far below the 10 points the weakest material needs to stand. " +
                "0 restores the exact comparison.",
                advanced: true,
                valMin: 0f,
                valMax: 1f);

            QuietBackoff = ValConfig.BindServerConfig(
                ValConfig.SectionPerformance,
                "Settled Piece Patience",
                3,
                "How many identical support re-checks in a row let a piece see a neighbor's small drift " +
                "late. Building, destroying, damage, repairs and terrain edits always wake it at once; " +
                "0 turns this off.",
                advanced: true,
                valMin: 0,
                valMax: 10);

            WakeStats = ValConfig.BindServerConfig(
                ValConfig.SectionDebug,
                "Log Support Wake Stats",
                false,
                "Diagnostic. Logs a breakdown of support wakes every 30 s, used to size 'Support Change " +
                "Threshold'; one physics query per 32 support re-checks makes it cheap but not free.",
                advanced: true);
        }

        // Bounds how stale a value can get, a few minutes at most, if a mod moves built pieces without a wake.
        private const int MaxSkipStreak = 9;

        // The threshold setting's ceiling.
        private const int QuietRunsCap = 16;

        // Grid of support envelopes in the XZ plane; one spans 1 to 4 cells of 8 m.
        private const float CellSize = 8f;

        // Collider reach of the largest building pieces, for ones with no envelope yet (SetupColliders is lazy).
        private const float FallbackWakeRadius = 5f;

        internal sealed class PieceState {
            public bool m_computed;
            public bool m_dirty;
            public int m_skips;

            // What the last real recompute produced, which the stored support should hold; see SkipOutOfAreaStamp.
            public bool m_hasRealSupport;
            public float m_realSupport;

            // Recomputes in a row that gave the same value, and whether the pending wake is a structural event
            // rather than a neighbor's drift. See MayDeferWeakWake.
            public int m_quietRuns;
            public bool m_strongWake;

            // The grid cells holding this piece; null while unregistered.
            public Cell[] m_cells;

            // For the wear visit; see WearBlockReason.
            public bool m_wetSleepable;    // last ran visit found it roofed and dry (may sleep while wet)
            public bool m_wearWake;        // damage/repair/roof-change; next visit must run
            public bool m_geoCached;       // position captured (static pieces, captured once)
            public float m_x;
            public float m_y;
            public float m_z;
        }

        private struct Envelope {
            // Kept here so Unregister can find the grid entries whichever of the two maps OnDestroy cleared first.
            public PieceState m_state;
            public int m_x0, m_z0, m_x1, m_z1;
            public float m_minX, m_minZ, m_maxX, m_maxZ;
            public float m_minY, m_maxY;
        }

        // Carries the envelope and state so a wake needs no dictionary probe; the state is also the entry's identity.
        internal struct GridEntry {
            public PieceState m_state;
            public float m_minX, m_minZ, m_maxX, m_maxZ;
            public float m_minY, m_maxY;
        }

        // An array and a count, not a List, whose indexer copies the struct out through a bounds-checked call:
        // a wake scan reads thousands of these.
        internal sealed class Cell {
            public GridEntry[] m_entries = new GridEntry[4];
            public int m_count;

            // Entries not already dirty. Only those can be woken, so a cell at zero is skipped whole.
            public int m_clean;

            public void Add(GridEntry entry) {
                if (m_count == m_entries.Length) {
                    System.Array.Resize(ref m_entries, m_count * 2);
                }

                m_entries[m_count++] = entry;
            }

            // A swap with the tail; the vacated slot is cleared so it does not keep a removed piece's state alive.
            public void RemoveAt(int index) {
                m_entries[index] = m_entries[--m_count];
                m_entries[m_count] = default(GridEntry);
            }
        }

        // A box, because the envelope and transform are gone by the time the flush sweeps.
        private struct WakeBox {
            public float m_minX, m_minZ, m_maxX, m_maxZ;
            public float m_minY, m_maxY;
            public int m_x0, m_z0, m_x1, m_z1;
        }

        // Both piece maps are keyed on GetInstanceID(); see TeardownHooks for the rationale and
        // the liveness invariant an int key depends on.
        private static readonly Dictionary<int, PieceState> States = new Dictionary<int, PieceState>();
        private static readonly Dictionary<long, Cell> Grid = new Dictionary<long, Cell>();
        private static readonly Dictionary<int, Envelope> Registered = new Dictionary<int, Envelope>();

        // This frame's destroy wakes, and the pooled per-cell scratch the flush buckets them into.
        private static readonly List<WakeBox> PendingWakes = new List<WakeBox>();
        private static readonly Dictionary<long, List<int>> WakeCells = new Dictionary<long, List<int>>();
        private static readonly Stack<List<int>> WakeCellPool = new Stack<List<int>>();

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(SupportSleepPatch));

        // A sleeping piece is woken only by the hooks in this class, so the sleep decision stands
        // down to vanilla's revalidation if any of them is missing.
        private static readonly HookHealth Hooks = new HookHealth(
            typeof(SupportSleepPatch),
            "Support sleep",
            () => HasOwnHook("ClearCachedSupport")
               && PatchHelper.HasHook(AccessTools.DeclaredMethod(typeof(WearNTear), "OnDestroy"), typeof(TeardownHooks.PieceHook))
               && HasOwnHook("SetupColliders")
               && HasOwnHook("UpdateSupport")
               && HasOwnHook("Awake")
               && HasOwnHook("UpdateWear")
               && HasOwnHook("ApplyDamage")
               && HasOwnHook("RPC_Repair")
               && HasOwnHook("UpdateCover")
               && PatchHelper.HasHook(AccessTools.DeclaredMethod(typeof(WearNTearUpdater), "Update"), typeof(UpdaterHook)));

        private static bool HasOwnHook(string wearNTearMethod) =>
            PatchHelper.HasHook(AccessTools.DeclaredMethod(typeof(WearNTear), wearNTearMethod), typeof(SupportSleepPatch));

        // "Log Support Wake Stats" counters. The flag is refreshed once a frame so the hot paths
        // read a field, not a config entry.
        private static bool _statsOn;
        private static float _statsSince;
        private static long _statVisits, _statFirstCompute, _statIdentical;

        // Relative to the material's maximum, which runs from 100 (wood) to 5000 (ancient).
        private static long _statRelTenth, _statRelOne, _statRelTen, _statRelHuge;
        private static long _statWaves, _wakeCandidates, _wakeWoken, _wakeCellsSkipped;

        // The out-of-area max-support stamp (see SkipOutOfAreaStamp): stamps skipped, stored
        // placeholders put back, wear visits that changed support outside UpdateSupport,
        // recomputes leaving max, recomputes arriving at max.
        private static long _statStampSkipped, _statStampRepaired, _statUnhandledChange;
        private static long _statLeftMax, _statReachedMax;
        private static long _statWeakDeferred;

        // One recompute in ProbeInterval re-runs its overlap query with a larger buffer, to report how often
        // vanilla's 128-collider buffer truncates. Sampled because it is a real physics query.
        private const int ProbeInterval = 32;
        private static readonly Collider[] ProbeBuffer = new Collider[512];
        private static int _probeCountdown;
        private static long _probeBoxes, _probeSaturated, _probeWorst;

        private const float WakeStatsIntervalSeconds = 30f;

        private static void SampleWakeStats() {
            bool on = WakeStats != null && WakeStats.Value;
            if (on != _statsOn) {
                _statsOn = on;
                _statsSince = Time.time;
                ClearWakeStats();
                if (!on) { return; }
            }

            if (!on || Time.time - _statsSince < WakeStatsIntervalSeconds) { return; }

            float seconds = Time.time - _statsSince;
            Logger.LogInfo(
                $"Support wake stats ({seconds:F0}s): {_statVisits} recompute(s) - " +
                $"{_statFirstCompute} first, {_statIdentical} identical; changed by " +
                $"<=0.1% {_statRelTenth}, <=1% {_statRelOne}, <=10% {_statRelTen}, " +
                $">10% {_statRelHuge} of max support. {_statWaves} wave(s) fanned out over " +
                $"{_wakeCandidates} candidate(s), waking {_wakeWoken}; " +
                $"{_wakeCellsSkipped} fully-awake cell(s) skipped. " +
                $"Weak wakes deferred by settled pieces: {_statWeakDeferred}. " +
                $"Out-of-area max-support stamps skipped {_statStampSkipped}, stored " +
                $"placeholders put back {_statStampRepaired}, changes outside a recompute " +
                $"{_statUnhandledChange}; changes leaving max {_statLeftMax}, reaching max " +
                $"{_statReachedMax}. " +
                $"Overlap probe (1 in {ProbeInterval}): {_probeBoxes} box(es), {_probeSaturated} " +
                $"at or over the {WearNTear.s_tempColliders.Length} limit, worst {_probeWorst}.");

            _statsSince = Time.time;
            ClearWakeStats();
        }

        // Same boxes and layer mask as vanilla with four times the buffer, so a result at or above vanilla's
        // array length is a box vanilla truncated.
        private static void ProbeOverlapLimit(WearNTear piece) {
            List<WearNTear.BoundData> bounds = piece.m_bounds;
            if (bounds == null || WearNTear.s_rayMask == 0) { return; }

            int vanillaLimit = WearNTear.s_tempColliders.Length;

            for (int i = 0; i < bounds.Count; i++) {
                WearNTear.BoundData bound = bounds[i];
                int found = Physics.OverlapBoxNonAlloc(
                    bound.m_pos, bound.m_size, ProbeBuffer, bound.m_rot, WearNTear.s_rayMask);

                _probeBoxes++;
                if (found >= vanillaLimit) { _probeSaturated++; }
                if (found > _probeWorst) { _probeWorst = found; }
            }
        }

        private static void ClearWakeStats() {
            _statVisits = 0;
            _statFirstCompute = 0;
            _statIdentical = 0;
            _statRelTenth = 0;
            _statRelOne = 0;
            _statRelTen = 0;
            _statRelHuge = 0;
            _statWaves = 0;
            _wakeCandidates = 0;
            _wakeWoken = 0;
            _wakeCellsSkipped = 0;
            _statStampSkipped = 0;
            _statStampRepaired = 0;
            _statUnhandledChange = 0;
            _statWeakDeferred = 0;
            _statLeftMax = 0;
            _statReachedMax = 0;
            _probeBoxes = 0;
            _probeSaturated = 0;
            _probeWorst = 0;
        }

        private const int VerifyReportInterval = 25000;
        private static bool _verifyActive;
        private static long _verifyEvaluated;
        private static long _verifyWouldSkip;
        private static long _verifyDivergences;
        private static int _evaluatedSinceReport;

        internal struct Snapshot {
            public PieceState m_state;
            public float m_prevSupport;
            public bool m_skipped;
            public bool m_predictedSkip;
        }

        // The only writer of m_dirty: the cells' clean counts are exact only if every transition passes here.
        private static void SetDirty(PieceState state, bool dirty, bool strong = false) {
            // Before the early-out: a destroy reaching a piece already dirty from a neighbor's drift must still
            // upgrade the wake, or it would be deferred as drift.
            if (dirty && strong) { state.m_strongWake = true; }

            if (state.m_dirty == dirty) { return; }
            state.m_dirty = dirty;

            Cell[] cells = state.m_cells;
            if (cells == null) { return; }

            int delta = dirty ? -1 : 1;
            for (int i = 0; i < cells.Length; i++) { cells[i].m_clean += delta; }
        }

        private static PieceState GetState(WearNTear piece) {
            int id = piece.GetInstanceID();
            if (!States.TryGetValue(id, out PieceState state)) {
                state = new PieceState();
                States.Add(id, state);
            }

            return state;
        }

        // 0 when the support check may sleep, else the first failing condition, for the verify summary. Dirty is
        // split into wakes that must run and ones the backoff would defer.
        private static readonly string[] SupportBlockNames = {
            "sleepable", "support-cold", "dirty-structural", "streak-cap", "unsupported",
            "dirty-unsettled",
        };
        private static readonly long[] SupportBlockCounts = new long[6];

        private static int SupportBlockReason(WearNTear piece, PieceState state) {
            if (!state.m_computed) { return 1; }
            if (state.m_dirty && !MayDeferWeakWake(state)) { return state.m_strongWake ? 2 : 5; }
            if (state.m_skips >= MaxSkipStreak) { return 3; }
            if (piece.m_support < piece.GetMinSupport()) { return 4; }
            return 0;
        }

        // The one heuristic here. While anything streams in, a large base keeps recomputing support that comes out
        // the same, so a piece with several identical results running may defer a neighbor's drift. Structural wakes
        // are never deferred, MaxSkipStreak caps the staleness, and threshold 0 turns the heuristic off.
        private static bool MayDeferWeakWake(PieceState state) {
            if (state.m_strongWake) { return false; }

            int threshold = QuietBackoff != null ? QuietBackoff.Value : 0;
            return threshold > 0 && state.m_quietRuns >= threshold;
        }

        // Support is a pure function of a piece's neighborhood, so a computed piece may skip this until
        // woken. A skipped call leaves vanilla's four parallel cache lists untouched, so they stay in step.
        // First, so the value it remembers is the one from before the visit. A mod whose prefix replaces
        // UpdateSupport (ValheimPerformanceOptimizations) has written its answer by the time a later
        // prefix runs, so the postfix would see no change and the relaxation wave would stop here.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch("UpdateSupport")]
        private static bool UpdateSupportPrefix(WearNTear __instance, out Snapshot __state) {
            __state = default;
            _supportVisitedFor = __instance;
            FlushDestroyWakes();
            if (ApiSwitch.Off || !Hooks.Healthy) { return true; }

            PieceState state = GetState(__instance);
            __state.m_state = state;
            __state.m_prevSupport = __instance.m_support;

            // A piece that never computed under this tracking may still hold the Awake
            // placeholder, so a first compute measures "changed" against the persisted value
            // rather than against GetMaxSupport(); otherwise every arrival seeds a wave.
            if (!state.m_computed && __instance.m_nview != null && __instance.m_nview.IsValid()
                && __instance.m_nview.GetZDO().GetFloat(ZDOVars.s_support, out float stored)) {
                __state.m_prevSupport = stored;
            }

            int blockReason = SupportBlockReason(__instance, state);
            bool wouldSkip = blockReason == 0;

            if (Verify != null && Verify.Value) {
                _verifyActive = true;
                _verifyEvaluated++;
                SupportBlockCounts[blockReason]++;
                if (wouldSkip) { _verifyWouldSkip++; }
                __state.m_predictedSkip = wouldSkip;

                if (++_evaluatedSinceReport >= VerifyReportInterval) {
                    _evaluatedSinceReport = 0;
                    LogVerifySummary("periodic");
                }

                return true;
            }

            if (_verifyActive) {
                _verifyActive = false;
                LogVerifySummary("final");
                _verifyEvaluated = 0;
                _verifyWouldSkip = 0;
                _verifyDivergences = 0;
                _evaluatedSinceReport = 0;
                _wearSkipped = 0;
                System.Array.Clear(SupportBlockCounts, 0, SupportBlockCounts.Length);
            }

            if (wouldSkip) {
                state.m_skips++;
                __state.m_skipped = true;
                if (_statsOn && state.m_dirty) { _statWeakDeferred++; }
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch("UpdateSupport")]
        private static void UpdateSupportPostfix(WearNTear __instance, Snapshot __state) {
            PieceState state = __state.m_state;
            if (state == null || __state.m_skipped) { return; }

            // Vanilla ran to completion: this piece's answer is now current. The marker tells
            // UpdateWearPostfix that any support change this call was handled here.
            _supportHandledFor = __instance;
            float delta = __instance.m_support - __state.m_prevSupport;
            if (delta < 0f) { delta = -delta; }

            // A tolerance so a neighbor's last-decimal drift does not keep the wave alive; the
            // piece still stores the exact value, only the notification is gated.
            float epsilon = WakeEpsilon != null ? WakeEpsilon.Value : 0f;
            bool changed = epsilon > 0f ? delta > epsilon : delta != 0f;

            if (_statsOn) {
                _statVisits++;
                if (!state.m_computed) { _statFirstCompute++; }
                else if (delta == 0f) { _statIdentical++; }
                else {
                    float maxSupport = __instance.GetMaxSupport();
                    float relative = maxSupport > 0f ? delta / maxSupport : 1f;

                    if (relative <= 0.001f) { _statRelTenth++; }
                    else if (relative <= 0.01f) { _statRelOne++; }
                    else if (relative <= 0.1f) { _statRelTen++; }
                    else { _statRelHuge++; }

                    if (__state.m_prevSupport.Equals(maxSupport)) { _statLeftMax++; }
                    if (__instance.m_support.Equals(maxSupport)) { _statReachedMax++; }
                }

                if (--_probeCountdown <= 0) {
                    _probeCountdown = ProbeInterval;
                    ProbeOverlapLimit(__instance);
                }
            }

            if (__state.m_predictedSkip && changed) {
                _verifyDivergences++;
                Logger.LogError(
                    $"Support sleep verify: DIVERGED on '{__instance.name}' - predicted quiet, " +
                    $"but support changed {__state.m_prevSupport} -> {__instance.m_support}. " +
                    "A wake signal is missing. Please report this - leave 'Verify Support " +
                    "Sleep' on until it is understood.");
            }

            state.m_computed = true;
            state.m_realSupport = __instance.m_support;
            state.m_hasRealSupport = true;
            SetDirty(state, false);
            state.m_strongWake = false;
            state.m_skips = 0;

            // A ran recompute that moved nothing is what earns the backoff; any real change
            // spends the whole run, so the evidence has to be rebuilt from scratch.
            if (changed) { state.m_quietRuns = 0; }
            else if (state.m_quietRuns < QuietRunsCap) { state.m_quietRuns++; }

            // The relaxation wave: a changed value is exactly the event neighbors must see.
            if (changed) {
                if (_statsOn) { _statWaves++; }

                // A neighbor's value moving is the WEAK signal: it is what the backoff above is
                // allowed to defer, precisely because it is the one wake that a piece with a flat
                // history can afford to see late.
                DirtyNeighbors(__instance, state, false);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch("ClearCachedSupport")]
        private static void ClearCachedSupportPostfix(WearNTear __instance) {
            // Every vanilla invalidation - terrain edits, the cross-client RPC, the broadcast a
            // freshly placed piece performs, remote damage - funnels through here, and all of
            // them are structural.
            if (States.TryGetValue(__instance.GetInstanceID(), out PieceState state)) { SetDirty(state, true, true); }
        }

        // Set by UpdateSupport's postfix. A support change across UpdateWear without it was written elsewhere.
        private static WearNTear _supportHandledFor;

        // Set on entry to UpdateSupport, run or skipped, which vanilla only reaches inside the active area: its
        // out-of-area stamp did not run on this visit.
        private static WearNTear _supportVisitedFor;

        // The conditions for skipping a whole UpdateWear visit, tested in WearBlockReason:
        //  - the support half would sleep;
        //  - this machine owns the piece (a non-owner's visit is what shows remote damage);
        //  - the world is dry, or the last visit found the piece roofed and dry; exposed pieces never sleep while wet;
        //  - the piece is above y=35, higher than any wave, so IsUnderWater needs no physics query;
        //  - its biome is known and not Ashlands, whose ash and lava timers must run;
        //  - it is inside the active area (SkipOutOfAreaStamp handles the rest);
        //  - it was not damaged or repaired since its last visit.

        private const float NeverUnderwaterY = 35f;

        // EnvMan.IsWet follows the current environment, and some biomes are wet around the clock, so a base on a
        // biome border flips it every few steps. A value counts once it has held this long.
        private const float WeatherDebounceSeconds = 5f;

        private static bool _worldWet = true;
        private static bool _pendingWet = true;
        private static float _pendingSince;
        private static int _centerFrame = -1;

        // ZNetScene.PointInsideActiveArea's inputs, sampled once a frame.
        private static Vector3 _centerZonePos;
        private static float _activeAreaChebyshev;
        private static float _activeAreaRadiusSq;

        // One weather sample and one ring per frame, shared by every visit.
        [HarmonyPatch(typeof(WearNTearUpdater))]
        internal static class UpdaterHook {
            [HarmonyPrefix]
            [HarmonyPatch("Update")]
            private static void UpdatePrefix() {
                // Before the updater's own sleep check, so deaths queued last frame are drained every frame.
                FlushDestroyWakes();
                SampleWakeStats();

                bool wet = EnvMan.IsWet();
                if (wet != _pendingWet) {
                    _pendingWet = wet;
                    _pendingSince = Time.time;
                }

                if (_pendingWet != _worldWet && Time.time - _pendingSince >= WeatherDebounceSeconds) {
                    _worldWet = _pendingWet;
                }

                int frame = Time.frameCount;
                if (frame != _centerFrame && ZNet.instance != null && ZoneSystem.instance != null) {
                    _centerFrame = frame;
                    _centerZonePos = ZoneSystem.GetZonePos(ZoneSystem.GetZone(ZNet.instance.GetReferencePosition()));

                    SimulationDistance simulationDistance = ZNet.instance.GetSyncedSimulationDistance();
                    float zoneSize = ZoneSystem.instance.m_zoneSize;
                    _activeAreaChebyshev = (simulationDistance.NearSimulationDistance == 1 ? 1f : 1.5f) * zoneSize;

                    // Vanilla applies the radial cut at one simulation distance only; negative turns it off.
                    if (simulationDistance.NearSimulationDistance == 2 && !simulationDistance.IsClassic) {
                        float radius = zoneSize * 1.75f;
                        _activeAreaRadiusSq = radius * radius;
                    } else {
                        _activeAreaRadiusSq = -1f;
                    }
                }
            }
        }

        internal struct WearSnapshot {
            public PieceState m_state;
            public float m_prevSupport;
            public float m_prevHealthPct;
            public bool m_prevRainWet;
            public bool m_skipped;
            public bool m_predictedSkip;
        }

        // For the support verify's summary.
        private static long _wearSkipped;

        private static long _wearVisits;
        private static long _wearWouldSkip;
        private static long _wearDivergences;
        private static int _wearSinceReport;
        private static bool _wearVerifyActive;

        // 0 when the visit may sleep, else the first failing condition, for the verify summary.
        private static readonly string[] WearBlockNames = {
            "sleepable", "damage-wake", "wet-exposed", "support-cold", "geometry/waterline",
            "biome", "outside-ring", "not-owner", "support-dirty", "streak-cap", "unsupported",
        };
        private static readonly long[] WearBlockCounts = new long[11];

        private static int WearBlockReason(WearNTear piece, PieceState state) {
            if (state.m_wearWake) { return 1; }

            // A roof keeps the rain branch inert while wet, and UpdateCover, which this fix never skips, keeps
            // m_haveRoof fresh. A piece never visited has m_wetSleepable false, so its first visit always runs.
            if (_worldWet && !state.m_wetSleepable) { return 2; }

            // Reset by UpdateSupport's postfix, or by the wear visit for pieces that have no support wear.
            if (state.m_skips >= MaxSkipStreak) { return 9; }

            // Vanilla never calls UpdateSupport for a piece without support wear, so it never becomes computed.
            if (piece.m_noSupportWear) {
                if (!state.m_computed) { return 3; }
                // Without the backoff here too, a piece whose support half would sleep still pays for the full visit.
                if (state.m_dirty && !MayDeferWeakWake(state)) { return 8; }
                if (piece.m_support < piece.GetMinSupport()) { return 10; }
            }

            if (!state.m_geoCached || state.m_y <= NeverUnderwaterY) { return 4; }
            if (piece.m_biome == Heightmap.Biome.None || piece.m_biome == Heightmap.Biome.AshLands
                || piece.m_inAshlands) { return 5; }

            if (OutsideCachedRing(state)) { return 6; }

            if (!piece.m_nview.IsValid() || !piece.m_nview.IsOwner()) { return 7; }

            return 0;
        }

        // ZNetScene.PointInsideActiveArea negated, without the array Utils.ChebyshevDistance allocates.
        private static bool OutsideCachedRing(PieceState state) {
            float dx = state.m_x - _centerZonePos.x;
            float dz = state.m_z - _centerZonePos.z;
            if (dx < 0f) { dx = -dx; }
            if (dz < 0f) { dz = -dz; }
            if ((dx > dz ? dx : dz) > _activeAreaChebyshev) { return true; }
            return _activeAreaRadiusSq >= 0f && dx * dx + dz * dz >= _activeAreaRadiusSq;
        }

        [HarmonyPrefix]
        [HarmonyPatch("UpdateWear")]
        private static bool UpdateWearPrefix(WearNTear __instance, float time, out WearSnapshot __state) {
            __state = default;
            __state.m_prevSupport = __instance.m_support;
            _supportHandledFor = null;
            _supportVisitedFor = null;
            FlushDestroyWakes();

            if (ApiSwitch.Off || !Hooks.Healthy) { return true; }

            PieceState state = GetState(__instance);
            __state.m_state = state;

            int blockReason = WearBlockReason(__instance, state);
            bool wouldSkip = blockReason == 0;

            if (WearVerify != null && WearVerify.Value) {
                _wearVerifyActive = true;
                _wearVisits++;
                WearBlockCounts[blockReason]++;
                if (wouldSkip) { _wearWouldSkip++; }
                __state.m_predictedSkip = wouldSkip;
                __state.m_prevHealthPct = __instance.m_healthPercentage;
                __state.m_prevRainWet = __instance.m_rainWet;

                if (++_wearSinceReport >= 25000) {
                    _wearSinceReport = 0;
                    LogWearVerifySummary("periodic");
                }

                // Also while verifying: the stamp changes only the stored value, which the verify does not compare.
                return !SkipOutOfAreaStamp(__instance, state, time, ref __state);
            }

            if (_wearVerifyActive) {
                _wearVerifyActive = false;
                LogWearVerifySummary("final");
                _wearVisits = 0;
                _wearWouldSkip = 0;
                _wearDivergences = 0;
                _wearSinceReport = 0;
                System.Array.Clear(WearBlockCounts, 0, WearBlockCounts.Length);
            }

            if (wouldSkip) {
                state.m_skips++;
                __state.m_skipped = true;
                _wearSkipped++;
                return false;
            }

            return !SkipOutOfAreaStamp(__instance, state, time, ref __state);
        }

        // Outside the active area vanilla's UpdateWear stores GetMaxSupport() whenever the in-memory value differs,
        // and never assigns the in-memory one, so it does so on every visit. With anything restoring the real value
        // that is two writes a second, each re-sending the piece to every peer, so a piece with a real value skips the
        // visit. The cached ring picks candidates and vanilla's own test confirms them.
        private static bool SkipOutOfAreaStamp(WearNTear piece, PieceState state, float time, ref WearSnapshot snapshot) {
            if (!state.m_hasRealSupport || !state.m_geoCached || !OutsideCachedRing(state)) { return false; }

            ZNetView nview = piece.m_nview;
            if (nview == null || !nview.IsValid() || !nview.IsOwner() || !piece.ShouldUpdate(time)) { return false; }
            if (!ZNetScene.instance.OutsideActiveArea(piece.transform.position)) { return false; }

            snapshot.m_skipped = true;
            if (_statsOn && !piece.m_support.Equals(piece.GetMaxSupport())) { _statStampSkipped++; }
            RepairStampedSupport(piece, state);
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch("UpdateWear")]
        private static void UpdateWearPostfix(WearNTear __instance, WearSnapshot __state) {
            // Turned off, nothing sleeps, so there is nobody to tell about a change.
            if (__state.m_skipped || ApiSwitch.Off) { return; }

            PieceState state = __state.m_state;
            if (state != null) {
                if (__state.m_predictedSkip
                    && (!__instance.m_support.Equals(__state.m_prevSupport)
                        || !__instance.m_healthPercentage.Equals(__state.m_prevHealthPct)
                        || __instance.m_rainWet != __state.m_prevRainWet)) {
                    _wearDivergences++;
                    Logger.LogError(
                        $"Wear sleep verify: DIVERGED on '{__instance.name}' - predicted quiet, " +
                        "but the visit changed support, health or wetness. A wake signal is " +
                        "missing. Please report this - leave 'Verify Wear Sleep' on until it is " +
                        "understood, so every visit runs the game's own way.");
                }

                // m_haveRoof can be stale after a dry spell; harmless, since UpdateCover corrects it within seconds of rain
                // and rain wear needs a full wet minute.
                state.m_wetSleepable = __instance.m_haveRoof && !__instance.m_rainWet;
                state.m_wearWake = false;

                // UpdateSupport's postfix resets the streak for every other piece.
                if (!__instance.m_noSupportWear) { state.m_skips = 0; }

                if (!state.m_geoCached && __instance.m_nview != null && __instance.m_nview.IsValid()) {
                    Vector3 piecePosition = __instance.transform.position;
                    state.m_x = piecePosition.x;
                    state.m_y = piecePosition.y;
                    state.m_z = piecePosition.z;
                    state.m_geoCached = true;
                }
            }

            // Any other visit may have run vanilla's stamp, and putting the real value back after it is the write loop
            // again. The state is null when the prefix stood down.
            if (ReferenceEquals(_supportVisitedFor, __instance)) { RepairStampedSupport(__instance, state); }

            if (ReferenceEquals(_supportHandledFor, __instance)) {
                return;
            }

            if (__instance.m_support.Equals(__state.m_prevSupport)) { return; }

            // Written without UpdateSupport (destruction zeroes it, a mod may stamp it), so the piece must not sleep on
            // it and its neighbors are told.
            if (_statsOn) { _statUnhandledChange++; }

            PieceState changedState = GetState(__instance);
            SetDirty(changedState, true, true);
            DirtyNeighbors(__instance, changedState, true);
        }

        // Puts a max-support placeholder in the stored support, which non-owners read and Awake restores from, back
        // to the last real value. Only on a visit where vanilla's stamp cannot have run; after one that may have, this
        // is the endless write loop SkipOutOfAreaStamp ends.
        private static void RepairStampedSupport(WearNTear piece, PieceState state) {
            if (state == null || !state.m_hasRealSupport) { return; }
            if (piece.m_nview == null || !piece.m_nview.IsValid() || !piece.m_nview.IsOwner()) { return; }

            float maxSupport = piece.GetMaxSupport();
            if (state.m_realSupport.Equals(maxSupport)) { return; }

            ZDO zdo = piece.m_nview.GetZDO();
            if (!zdo.GetFloat(ZDOVars.s_support, out float stored) || !stored.Equals(maxSupport)) { return; }

            zdo.Set(ZDOVars.s_support, state.m_realSupport);
            if (_statsOn) { _statStampRepaired++; }
        }

        // A roof change alters whether a piece may sleep while wet, so the next visit runs and records it again.
        [HarmonyPrefix]
        [HarmonyPatch("UpdateCover")]
        private static void UpdateCoverPrefix(WearNTear __instance, out bool __state) {
            __state = __instance.m_haveRoof;
        }

        [HarmonyPostfix]
        [HarmonyPatch("UpdateCover")]
        private static void UpdateCoverPostfix(WearNTear __instance, bool __state) {
            if (__instance.m_haveRoof == __state) { return; }
            if (States.TryGetValue(__instance.GetInstanceID(), out PieceState state)) { state.m_wearWake = true; }
        }

        // Both change what UpdateVisual shows, so the next visit runs.
        [HarmonyPostfix]
        [HarmonyPatch("ApplyDamage")]
        private static void ApplyDamagePostfix(WearNTear __instance) {
            if (States.TryGetValue(__instance.GetInstanceID(), out PieceState state)) { state.m_wearWake = true; }
        }

        [HarmonyPostfix]
        [HarmonyPatch("RPC_Repair")]
        private static void RPC_RepairPostfix(WearNTear __instance) {
            if (States.TryGetValue(__instance.GetInstanceID(), out PieceState state)) { state.m_wearWake = true; }
        }

        // The colliders exist from here on, long before SetupColliders registers an envelope, so sleepers around them
        // are woken. Weakly: a piece streaming in is already part of its neighbors' values, and one a player builds
        // sends ClearCachedSupport.
        [HarmonyPostfix]
        [HarmonyPatch("Awake")]
        private static void AwakePostfix(WearNTear __instance) {
            // Turned off, a piece keeps vanilla's placeholder until its first UpdateSupport.
            if (ApiSwitch.Off) { return; }

            // Vanilla starts every piece at maximum support and never restores the saved value, so its first
            // UpdateSupport would wake the neighborhood for a change that never happened. Nothing decides on the restored
            // value: UpdateWear checks HaveSupport only after UpdateSupport.
            if (__instance.m_nview != null && __instance.m_nview.IsValid()
                && __instance.m_nview.GetZDO().GetFloat(ZDOVars.s_support, out float stored)) {
                __instance.m_support = stored;
            }

            // Not in the grid yet, since registration is lazy, so it cannot wake itself.
            States.TryGetValue(__instance.GetInstanceID(), out PieceState state);

            Vector3 position = __instance.transform.position;
            WakeOverlapping(
                position.x - FallbackWakeRadius, position.z - FallbackWakeRadius,
                position.x + FallbackWakeRadius, position.z + FallbackWakeRadius,
                position.y - FallbackWakeRadius, position.y + FallbackWakeRadius, state, false);
        }

        private static long CellKey(int x, int z) => ((long)x << 32) | (uint)z;

        [HarmonyPostfix]
        [HarmonyPatch("SetupColliders")]
        private static void SetupCollidersPostfix(WearNTear __instance) {
            List<WearNTear.BoundData> bounds = __instance.m_bounds;
            if (bounds == null || bounds.Count == 0) { return; }
            Unregister(__instance.GetInstanceID());

            float minX = float.MaxValue, minZ = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxZ = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < bounds.Count; i++) {
                WearNTear.BoundData bound = bounds[i];

                // The oriented box's axis-aligned extent, never smaller than the truth. A sphere would take in the floors
                // above and below a flat piece.
                Matrix4x4 rotation = Matrix4x4.Rotate(bound.m_rot);
                Vector3 half = bound.m_size;
                float ex = Mathf.Abs(rotation.m00) * half.x + Mathf.Abs(rotation.m01) * half.y + Mathf.Abs(rotation.m02) * half.z;
                float ey = Mathf.Abs(rotation.m10) * half.x + Mathf.Abs(rotation.m11) * half.y + Mathf.Abs(rotation.m12) * half.z;
                float ez = Mathf.Abs(rotation.m20) * half.x + Mathf.Abs(rotation.m21) * half.y + Mathf.Abs(rotation.m22) * half.z;

                if (bound.m_pos.x - ex < minX) { minX = bound.m_pos.x - ex; }
                if (bound.m_pos.z - ez < minZ) { minZ = bound.m_pos.z - ez; }
                if (bound.m_pos.y - ey < minY) { minY = bound.m_pos.y - ey; }
                if (bound.m_pos.x + ex > maxX) { maxX = bound.m_pos.x + ex; }
                if (bound.m_pos.z + ez > maxZ) { maxZ = bound.m_pos.z + ez; }
                if (bound.m_pos.y + ey > maxY) { maxY = bound.m_pos.y + ey; }
            }

            Envelope envelope = new Envelope {
                m_state = GetState(__instance),
                m_x0 = Mathf.FloorToInt(minX / CellSize),
                m_z0 = Mathf.FloorToInt(minZ / CellSize),
                m_x1 = Mathf.FloorToInt(maxX / CellSize),
                m_z1 = Mathf.FloorToInt(maxZ / CellSize),
                m_minX = minX,
                m_minZ = minZ,
                m_maxX = maxX,
                m_maxZ = maxZ,
                m_minY = minY,
                m_maxY = maxY,
            };

            GridEntry entry = new GridEntry {
                m_state = envelope.m_state,
                m_minX = minX, m_minZ = minZ, m_maxX = maxX, m_maxZ = maxZ,
                m_minY = minY, m_maxY = maxY,
            };

            PieceState state = envelope.m_state;
            Cell[] cells = new Cell[(envelope.m_x1 - envelope.m_x0 + 1) * (envelope.m_z1 - envelope.m_z0 + 1)];
            int next = 0;

            for (int x = envelope.m_x0; x <= envelope.m_x1; x++) {
                for (int z = envelope.m_z0; z <= envelope.m_z1; z++) {
                    long key = CellKey(x, z);
                    if (!Grid.TryGetValue(key, out Cell cell)) {
                        cell = new Cell();
                        Grid.Add(key, cell);
                    }

                    cell.Add(entry);
                    if (!state.m_dirty) { cell.m_clean++; }
                    cells[next++] = cell;
                }
            }

            state.m_cells = cells;
            Registered[__instance.GetInstanceID()] = envelope;
        }

        private static void Unregister(int pieceId) {
            if (!Registered.TryGetValue(pieceId, out Envelope envelope)) { return; }

            for (int x = envelope.m_x0; x <= envelope.m_x1; x++) {
                for (int z = envelope.m_z0; z <= envelope.m_z1; z++) {
                    long key = CellKey(x, z);
                    if (!Grid.TryGetValue(key, out Cell cell)) { continue; }

                    for (int i = 0; i < cell.m_count; i++) {
                        if (ReferenceEquals(cell.m_entries[i].m_state, envelope.m_state)) {
                            cell.RemoveAt(i);
                            if (!envelope.m_state.m_dirty) { cell.m_clean--; }
                            break;
                        }
                    }

                    if (cell.m_count == 0) { Grid.Remove(key); }
                }
            }

            envelope.m_state.m_cells = null;
            Registered.Remove(pieceId);
        }

        // Takes the state so this path never probes the state map.
        private static void DirtyNeighbors(WearNTear piece, PieceState state, bool strong) {
            if (Registered.TryGetValue(piece.GetInstanceID(), out Envelope e)) {
                WakeOverlapping(e.m_minX, e.m_minZ, e.m_maxX, e.m_maxZ, e.m_minY, e.m_maxY, state, strong);
                return;
            }

            // Never registered (SetupColliders is lazy), but its colliders may have supported sleepers.
            Vector3 position = piece.transform.position;
            WakeOverlapping(
                position.x - FallbackWakeRadius, position.z - FallbackWakeRadius,
                position.x + FallbackWakeRadius, position.z + FallbackWakeRadius,
                position.y - FallbackWakeRadius, position.y + FallbackWakeRadius, state, strong);
        }

        // The grid is XZ only; without the Y test a change woke every floor above and below it.
        private static void WakeOverlapping(
            float minX, float minZ, float maxX, float maxZ, float minY, float maxY,
            PieceState exclude, bool strong) {
            int x0 = Mathf.FloorToInt(minX / CellSize), x1 = Mathf.FloorToInt(maxX / CellSize);
            int z0 = Mathf.FloorToInt(minZ / CellSize), z1 = Mathf.FloorToInt(maxZ / CellSize);

            for (int x = x0; x <= x1; x++) {
                for (int z = z0; z <= z1; z++) {
                    if (!Grid.TryGetValue(CellKey(x, z), out Cell cell)) { continue; }

                    // Every piece here is already awake.
                    if (cell.m_clean == 0) {
                        if (_statsOn) { _wakeCellsSkipped++; }
                        continue;
                    }

                    GridEntry[] entries = cell.m_entries;
                    int count = cell.m_count;
                    if (_statsOn) { _wakeCandidates += count; }

                    for (int i = 0; i < count; i++) {
                        PieceState state = entries[i].m_state;

                        // Already awake.
                        if (state.m_dirty) { continue; }

                        // Envelopes include the overlap margin, so this wakes a superset of the true neighbors, about 20 times
                        // smaller than everything sharing a cell.
                        if (entries[i].m_minX > maxX || entries[i].m_maxX < minX
                            || entries[i].m_minZ > maxZ || entries[i].m_maxZ < minZ
                            || entries[i].m_minY > maxY || entries[i].m_maxY < minY) { continue; }

                        if (ReferenceEquals(state, exclude)) { continue; }

                        SetDirty(state, true, strong);
                        if (_statsOn) { _wakeWoken++; }
                    }
                }
            }
        }

        /// <summary>
        /// The destroy half of the grid and state map, called from this mod's one
        /// WearNTear.OnDestroy postfix.
        /// </summary>
        internal static void OnPieceDestroyed(WearNTear piece, int pieceId) {
            // The box is captured first, since the envelope and transform go with the piece. By the flush the piece is
            // out of the grid, so it cannot wake itself.
            QueueDestroyWake(piece, pieceId);
            Unregister(pieceId);
            States.Remove(pieceId);
        }

        private static void QueueDestroyWake(WearNTear piece, int pieceId) {
            float minX, minZ, maxX, maxZ, minY, maxY;
            if (Registered.TryGetValue(pieceId, out Envelope e)) {
                minX = e.m_minX; minZ = e.m_minZ; maxX = e.m_maxX; maxZ = e.m_maxZ;
                minY = e.m_minY; maxY = e.m_maxY;
            } else {
                // The same box DirtyNeighbors falls back to.
                Vector3 position = piece.transform.position;
                minX = position.x - FallbackWakeRadius; minZ = position.z - FallbackWakeRadius;
                maxX = position.x + FallbackWakeRadius; maxZ = position.z + FallbackWakeRadius;
                minY = position.y - FallbackWakeRadius; maxY = position.y + FallbackWakeRadius;
            }

            PendingWakes.Add(new WakeBox {
                m_minX = minX, m_minZ = minZ, m_maxX = maxX, m_maxZ = maxZ,
                m_minY = minY, m_maxY = maxY,
                m_x0 = Mathf.FloorToInt(minX / CellSize), m_x1 = Mathf.FloorToInt(maxX / CellSize),
                m_z0 = Mathf.FloorToInt(minZ / CellSize), m_z1 = Mathf.FloorToInt(maxZ / CellSize),
            });
        }

        // Called every frame, even when the updater sleeps, and before both sleep decisions, so none is made on a
        // state a queued death would have changed.
        private static void FlushDestroyWakes() {
            if (PendingWakes.Count == 0) { return; }

            // A lone death is not worth the bucketing.
            if (PendingWakes.Count == 1) {
                WakeBox only = PendingWakes[0];
                WakeOverlapping(
                    only.m_minX, only.m_minZ, only.m_maxX, only.m_maxZ,
                    only.m_minY, only.m_maxY, null, true);
                PendingWakes.Clear();
                return;
            }

            for (int i = 0; i < PendingWakes.Count; i++) {
                WakeBox box = PendingWakes[i];
                for (int x = box.m_x0; x <= box.m_x1; x++) {
                    for (int z = box.m_z0; z <= box.m_z1; z++) {
                        long key = CellKey(x, z);
                        // Cells the collapse emptied.
                        if (!Grid.ContainsKey(key)) { continue; }

                        if (!WakeCells.TryGetValue(key, out List<int> boxes)) {
                            boxes = WakeCellPool.Count > 0 ? WakeCellPool.Pop() : new List<int>();
                            WakeCells.Add(key, boxes);
                        }

                        boxes.Add(i);
                    }
                }
            }

            foreach (KeyValuePair<long, List<int>> cellBoxes in WakeCells) {
                Cell cell = Grid[cellBoxes.Key];
                List<int> boxes = cellBoxes.Value;
                if (cell.m_clean == 0) {
                    if (_statsOn) { _wakeCellsSkipped++; }
                    boxes.Clear();
                    WakeCellPool.Push(boxes);
                    continue;
                }

                GridEntry[] entries = cell.m_entries;
                int count = cell.m_count;
                if (_statsOn) { _wakeCandidates += count; }

                for (int i = 0; i < count; i++) {
                    PieceState state = entries[i].m_state;

                    // Nothing is cleaned during a flush, so a piece the first box woke costs one branch for every later box.
                    if (state.m_dirty) { continue; }

                    for (int b = 0; b < boxes.Count; b++) {
                        WakeBox box = PendingWakes[boxes[b]];
                        if (entries[i].m_minX > box.m_maxX || entries[i].m_maxX < box.m_minX
                            || entries[i].m_minZ > box.m_maxZ || entries[i].m_maxZ < box.m_minZ
                            || entries[i].m_minY > box.m_maxY || entries[i].m_maxY < box.m_minY) { continue; }

                        // Structural, so never deferrable.
                        SetDirty(state, true, true);
                        if (_statsOn) { _wakeWoken++; }
                        break;
                    }
                }

                boxes.Clear();
                WakeCellPool.Push(boxes);
            }

            WakeCells.Clear();
            PendingWakes.Clear();
        }

        [HarmonyPatch(typeof(ZNetScene), "Shutdown")]
        internal static class ShutdownHook {
            [HarmonyPostfix]
            private static void Postfix() {
                States.Clear();
                Grid.Clear();
                Registered.Clear();
                PendingWakes.Clear();
                WakeCells.Clear();
                WakeCellPool.Clear();
            }
        }

        private static void LogVerifySummary(string kind) {
            var reasons = new System.Text.StringBuilder();
            for (int i = 1; i < SupportBlockCounts.Length; i++) {
                if (SupportBlockCounts[i] == 0) { continue; }
                if (reasons.Length > 0) { reasons.Append(", "); }
                reasons.Append(SupportBlockNames[i]).Append(' ').Append(SupportBlockCounts[i]);
            }

            // Visits the wear sleep skipped never reach this check, so many of those beside few support skips is expected.
            Logger.LogInfo(
                $"Support sleep verify ({kind}): {_verifyEvaluated} visit(s) reached the support " +
                $"check, would have skipped {_verifyWouldSkip}, {_verifyDivergences} " +
                $"divergence(s). Blocked by: {(reasons.Length > 0 ? reasons.ToString() : "nothing")}. " +
                $"The wear sleep skipped {_wearSkipped} visit(s) before this point.");
        }

        private static void LogWearVerifySummary(string kind) {
            var reasons = new System.Text.StringBuilder();
            for (int i = 1; i < WearBlockCounts.Length; i++) {
                if (WearBlockCounts[i] == 0) { continue; }
                if (reasons.Length > 0) { reasons.Append(", "); }
                reasons.Append(WearBlockNames[i]).Append(' ').Append(WearBlockCounts[i]);
            }

            Logger.LogInfo(
                $"Wear sleep verify ({kind}): {_wearVisits} visit(s) over {States.Count} " +
                $"tracked piece(s), would have skipped {_wearWouldSkip}, " +
                $"{_wearDivergences} divergence(s). " +
                $"Blocked by: {(reasons.Length > 0 ? reasons.ToString() : "nothing")}.");
        }

    }
}
