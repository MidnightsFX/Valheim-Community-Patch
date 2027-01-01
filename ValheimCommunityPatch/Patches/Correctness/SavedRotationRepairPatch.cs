using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Saves before 1.0.30 rounded rotations down, leaving building pieces half a degree short of the 22.5 degree steps.
    // A ZDO.Load postfix turns them back, and a LoadChunks postfix marks their chunks changed so the repair is saved.
    // With the admin's opt-in, old buildings return to the angles they were placed at on the next world load.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZDOMan))]
    internal static class SavedRotationRepairPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(SavedRotationRepairPatch),
                ValConfig.SectionCorrectness,
                "Repair Saved Rotations",
                false,
                "Turns building pieces that a save before Valheim 1.0.30 left half a degree off back when the world " +
                "loads, including any a 1 degree building mod placed at those angles (22, 67, 112 ... degrees); the " +
                "world load logs how many pieces sit there.");
        }

        // Older versions of this mod saved an object's exact rotation under this key, and marked pieces
        // deliberately placed at a repairable angle with it.
        private static readonly int ExactRotationKey = "VCP_ExactRotation".GetStableHashCode();

        // 22.5 degrees in the save's half-degree steps.
        private const int StepsPerPlacement = 45;
        private const int StepsPerTurn = 720;

        private static readonly List<ZDO> Repaired = new List<ZDO>();
        private static int _unrepaired;

        // Prefab hashes with a Piece component, collected as a world starts loading.
        private static HashSet<int> _pieces = new HashSet<int>();

        // An upright rotation exactly half a degree below a 22.5 degree step, as read from the save. A
        // building mod turning in 1 degree steps also places pieces there (22, 67, 112 ...), and a save
        // cannot tell the two apart, which is why the repair is off by default.
        private static bool LooksShifted(Vector3 saved) {
            if (saved.x != 0f || saved.z != 0f) { return false; }

            int steps = (int)(saved.y * 2f);
            return steps >= 0 && steps < StepsPerTurn && saved.y * 2f == steps && (steps + 1) % StepsPerPlacement == 0;
        }

        // Only the chunked format saves half degrees; the older ones kept rotations whole.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZDO), nameof(ZDO.Load))]
        private static void ZdoLoadPostfix(ZDO __instance, Version.World version) {
            if (version < Version.World.ChunkedSave) { return; }

            // Pieces only: trees and rocks land on these angles by chance.
            Vector3 rotation = __instance.m_rotation;
            if (!LooksShifted(rotation) || !_pieces.Contains(__instance.GetPrefab())) {
                ZDOExtraData.RemoveVec3(__instance.m_uid, ExactRotationKey);
                return;
            }

            // Placed at this angle. The mark stays, or the next load would take the piece for a shifted one.
            if (ZDOExtraData.GetVec3(__instance.m_uid, ExactRotationKey, out _)) { return; }

            if (!Enabled.Value) {
                _unrepaired++;
                return;
            }

            rotation.y = ((int)(rotation.y * 2f) + 1) % StepsPerTurn * 0.5f;
            __instance.m_rotation = rotation;
            Repaired.Add(__instance);
        }

        // The world loads in ZNet.Start, after ZNetScene.Awake has registered every prefab, modded ones
        // included, so the piece set is complete here.
        [HarmonyPrefix]
        [HarmonyPatch(nameof(ZDOMan.LoadChunks))]
        private static void LoadChunksPrefix() {
            Repaired.Clear();
            _unrepaired = 0;

            var pieces = new HashSet<int>();
            if (ZNetScene.instance != null) {
                foreach (KeyValuePair<int, GameObject> prefab in ZNetScene.instance.m_namedPrefabs) {
                    if (prefab.Value != null && prefab.Value.GetComponent<Piece>() != null) { pieces.Add(prefab.Key); }
                }
            }
            _pieces = pieces;
        }

        [HarmonyPostfix]
        [HarmonyPatch(nameof(ZDOMan.LoadChunks))]
        private static void LoadChunksPostfix() {
            if (Repaired.Count > 0) {
                Logger.LogInfo($"Repair Saved Rotations: turned {Repaired.Count} building piece(s) back by the half degree an earlier save took off.");
            }

            // LoadChunks ends by clearing the changed chunks, and only those are written by the next save.
            foreach (ZDO zdo in Repaired) {
                if (Game.instance.PortalPrefabHash.Contains(zdo.GetPrefab())) {
                    ZDOMan.instance.SetDirtyPortals();
                } else {
                    ZDOMan.instance.SetDirtySector(zdo);
                }
            }

            Repaired.Clear();

            if (_unrepaired > 0) {
                Logger.LogInfo(
                    $"{_unrepaired} building piece(s) sit exactly half a degree short of the game's rotation steps, as saves " +
                    "before Valheim 1.0.30 left them. Turn on 'Repair Saved Rotations' to turn them back.");
            }
        }
    }
}
