using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // ZDOMan indexes loaded ZDOs with Dictionary.Add, so an old save holding two with the same id refuses to load.
    // Swaps each Add in ZDOMan.Load for one that keeps the later ZDO, and drops the earlier one's data as it is read.
    // An old world damaged by a crash mid-write, a botched merge or a mod minting its own ids loads with a warning.
    // Provenance: ComfyMods/Atlas (GPL-3.0, redseiko).
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZDOMan))]
    internal static class ZdoLoadDuplicatePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(ZdoLoadDuplicatePatch),
                ValConfig.SectionCorrectness,
                "Tolerate Duplicate ZDOs On Load",
                true,
                "Loads an old world whose save contains duplicate object ids, keeping the later copy, instead of " +
                "failing to load.");
        }

        private static readonly MethodInfo DictionaryAddMethod =
            AccessTools.Method(typeof(Dictionary<ZDOID, ZDO>), nameof(Dictionary<ZDOID, ZDO>.Add));
        private static readonly MethodInfo AddOrReplaceMethod =
            AccessTools.Method(typeof(ZdoLoadDuplicatePatch), nameof(AddOrReplace));

        // Earlier copies replaced in the index, for LoadPostfix. Never released to the ZDO pool: that wipes the
        // field data stored under the id, which the kept copy shares.
        private static readonly List<ZDO> Displaced = new List<ZDO>();

        private static void AddOrReplace(Dictionary<ZDOID, ZDO> objectsById, ZDOID uid, ZDO zdo) {
            if (!Enabled.Value) {
                objectsById.Add(uid, zdo);
                return;
            }

            if (objectsById.TryGetValue(uid, out ZDO earlier)) {
                Logger.LogWarning(
                    $"Duplicate ZDO id {uid} in the save file; keeping the later one. " +
                    "This world was saved in a damaged state, but loading will continue.");

                // Portals are filed as they are read, and Load pairs them before it returns.
                Unfile(ZDOMan.instance, earlier);
                Displaced.Add(earlier);
            }

            objectsById[uid] = zdo;
        }

        // The old format's first write under an object's id, another Dictionary.Add. Fields the earlier copy
        // left there would mix into the later one's.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ZDOExtraData), nameof(ZDOExtraData.SetTimeCreated))]
        private static void SetTimeCreatedPrefix(ZDOID zid) {
            if (Enabled.Value && ZDOExtraData.s_tempTimeCreated.Remove(zid)) { ZDOExtraData.Release(null, zid); }
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(ZDOMan.Load))]
        private static void LoadPrefix() => Displaced.Clear();

        // Load files every other object it read by zone, replaced copies included, after indexing them all.
        [HarmonyPostfix]
        [HarmonyPatch(nameof(ZDOMan.Load))]
        private static void LoadPostfix(ZDOMan __instance) {
            foreach (ZDO earlier in Displaced) { Unfile(__instance, earlier); }
            Displaced.Clear();
        }

        private static void Unfile(ZDOMan zdoMan, ZDO zdo) {
            ZoneSystem.SectorIndex index = zdo.GetSectorIndex();
            RemoveExact(zdoMan.m_objectsBySector[index.Sector], zdo);

            if (!zdoMan.m_portalObjects.TryGetValue(index, out List<ZDO> portals)) { return; }

            RemoveExact(portals, zdo);
            if (portals.Count == 0) { zdoMan.m_portalObjects.Remove(index); }
        }

        // List.Remove compares ids, which both copies share.
        private static void RemoveExact(List<ZDO> zdos, ZDO zdo) {
            int at = zdos == null ? -1 : zdos.FindIndex(other => ReferenceEquals(other, zdo));
            if (at >= 0) { zdos.RemoveAt(at); }
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches. LoadChunks needs no rewrite: since
        // world version 31 the game gives every object a new id as it is read, so only older saves can clash.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(ZDOMan.Load))]
        private static IEnumerable<CodeInstruction> LoadTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            return PatchHelper.ReplaceCalls(
                instructions, DictionaryAddMethod, AddOrReplaceMethod, "ZDOMan.Load", expected: 3, patched: original,
                fix: typeof(ZdoLoadDuplicatePatch));
        }
    }
}
