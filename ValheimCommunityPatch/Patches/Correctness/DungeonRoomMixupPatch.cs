using System.Collections.Generic;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Dungeon generators share one room list, which another location's load can refill in the middle of a dungeon.
    // Prefixes and finalizes DungeonGenerator.GetAvailableRoomPrefabs to give each lookup a list of its own.
    // A dungeon is built from its own rooms, and no longer releases rooms another location is waiting for.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(DungeonGenerator), nameof(DungeonGenerator.GetAvailableRoomPrefabs))]
    internal static class DungeonRoomMixupPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(DungeonRoomMixupPatch),
                ValConfig.SectionCorrectness,
                "Fix Mixed Up Dungeon Rooms",
                true,
                "Keeps a dungeon or village from being built with another dungeon's rooms when both load at the same time.");
        }

        // The list is swapped rather than saved and refilled, so a loop over the shared one is not disturbed.
        [HarmonyPrefix]
        private static void Prefix(out List<DungeonDB.RoomData> __state) {
            __state = null;
            if (Enabled == null || !Enabled.Value) { return; }

            __state = DungeonGenerator.m_availableRooms;
            DungeonGenerator.m_availableRooms = new List<DungeonDB.RoomData>();
        }

        [HarmonyFinalizer]
        private static void Finalizer(List<DungeonDB.RoomData> __state) {
            if (__state != null) { DungeonGenerator.m_availableRooms = __state; }
        }
    }
}
