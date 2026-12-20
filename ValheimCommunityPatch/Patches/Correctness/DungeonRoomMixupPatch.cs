using System.Collections.Generic;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // All dungeon generators share one room list, and loading a room can finish another location's load, which refills it mid-dungeon.
    // Prefixes DungeonGenerator.GetAvailableRoomPrefabs to give that lookup a list of its own, and finalizes it to put the shared one back.
    // A dungeon is built from its own rooms, and no longer releases rooms that another location is still waiting for.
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
