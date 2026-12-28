using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Terrain {
    // Each zone keeps its own copy of a shared border, and once one side misses edits the ground cracks along the seam.
    // A Heightmap.ApplyModifiers postfix sets border vertices to the mean of the loaded neighbours' built borders.
    // Zone borders meet at one height with no crack, while edits and the saved terrain stay exactly vanilla's.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class HeightSeamReconcilePatch {
        private const string FixName = "Fix Terrain Height Seams";

        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(HeightSeamReconcilePatch),
                ValConfig.SectionTerrain,
                FixName,
                true,
                "Makes the ground on both sides of a zone border meet at the same height, closing cracks along " +
                "the 64 m zone line; the saved terrain is not changed.");

            // Rebuild what is loaded so the change shows at once; each rebuild records or drops the mean.
            Enabled.SettingChanged += (sender, args) => {
                foreach (Heightmap hmap in Heightmap.GetAllHeightmaps()) {
                    if (hmap != null && !hmap.IsDistantLod) { hmap.Poke(1); }
                }
            };
        }

        // A border vertex off the mean by more than this has its zone rebuilt.
        private const float RebuildTolerance = 0.001f;

        // Rebuilds in a row asked for here that may change a zone's own built border before it stops asking its
        // neighbours. Such a rebuild has nothing new to build, so the border only moves when another mod's heights
        // differ on every rebuild, or now and then when an edit lands in the same frame.
        private const int MaxUnsteadyRebuilds = 3;

        private sealed class Border {
            // The heights as the zone's last rebuild computed them, and as this fix then left them, per border slot.
            internal float[] Built;
            internal float[] Left;
            // Its queued rebuild was asked for here and by nothing else at the time.
            internal bool Asked;
            internal int Unsteady;
        }

        // Each zone heightmap's border. Keyed by instance id, removed in OnDestroy (see TeardownHooks for why an
        // int key).
        private static readonly Dictionary<int, Border> Borders = new Dictionary<int, Border>();

        private static bool _loggedUnsteady;

        // Border slot tables for one heightmap width (zone heightmaps all share it).
        private static int s_tableWidth = -1;
        private static int[] s_slotOfVertex;
        private static int[] s_vertexOfSlot;

        // The loaded neighbours with a recorded border of the zone being reconciled, indexed (dz + 1) * 3 + (dx + 1),
        // their borders, and the ones to poke: one set per pass level, since a pass can rebuild a neighbour from
        // inside itself (RebuildQueuedAcrossSeam).
        private static readonly Heightmap[][] NeighbourAt = { new Heightmap[9], new Heightmap[9] };
        private static readonly Border[][] BordersAt = { new Border[9], new Border[9] };
        private static readonly List<Heightmap>[] ToRebuildAt = { new List<Heightmap>(), new List<Heightmap>() };
        private static int s_level;

        // The border the zone being reconciled had built before this rebuild.
        private static float[] s_previous = new float[0];

        // Zones whose pass is running. Each sets its own border to the mean, so a pass inside another never pokes them.
        private static readonly List<Heightmap> InPass = new List<Heightmap>(2);

        [HarmonyPostfix]
        // Last, so the border recorded as built includes what other mods' postfixes change.
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Heightmap), "ApplyModifiers")]
        private static void ApplyModifiersPostfix(Heightmap __instance) {
            if (Enabled == null || !Enabled.Value) { return; }
            if (__instance.IsDistantLod || s_level >= NeighbourAt.Length) { return; }

            List<float> heights = __instance.m_heights;
            int width = __instance.m_width;
            int pitch = width + 1;
            if (width < 1 || heights == null || heights.Count != pitch * pitch) { return; }

            EnsureTables(width);
            int slots = s_vertexOfSlot.Length;

            int id = __instance.GetInstanceID();
            // Unedited ground until its saved compiler spawns and rebuilds it; counting this build rebuilt every
            // neighbour twice per zone load.
            if (TerrainComp.FindTerrainCompiler(__instance.transform.position) == null &&
                TerrainCompDuplicatePatch.FindSavedCompilers(__instance, null)) {
                Borders.Remove(id);
                return;
            }

            bool hadBorder = Borders.TryGetValue(id, out Border border);
            if (!hadBorder) {
                border = new Border { Built = new float[slots], Left = new float[slots] };
                Borders[id] = border;
            } else if (s_level == 0) {
                if (s_previous.Length != slots) { s_previous = new float[slots]; }
                Array.Copy(border.Built, s_previous, slots);
            }

            float[] built = border.Built;
            bool moved = false;
            for (int s = 0; s < slots; s++) {
                float h = heights[s_vertexOfSlot[s]];
                moved |= Mathf.Abs(h - built[s]) > RebuildTolerance;
                built[s] = h;
            }
            border.Unsteady = hadBorder && moved && border.Asked ? border.Unsteady + 1 : 0;
            border.Asked = false;

            Heightmap[] neighbours = NeighbourAt[s_level];
            Border[] borders = BordersAt[s_level];
            List<Heightmap> toRebuild = ToRebuildAt[s_level];
            InPass.Add(__instance);
            try {
                if (FindNeighbours(__instance, neighbours, borders)) {
                    if (hadBorder && s_level == 0) { RebuildQueuedAcrossSeam(__instance, built, neighbours); }
                    Reconcile(__instance, border, neighbours, borders, toRebuild);
                }
                for (int s = 0; s < slots; s++) { border.Left[s] = heights[s_vertexOfSlot[s]]; }
            } finally {
                RemoveRef(InPass, __instance);
                Array.Clear(neighbours, 0, neighbours.Length);
                Array.Clear(borders, 0, borders.Length);
                toRebuild.Clear();
            }
        }

        // Unity's == on these lists' elements is a native call; a pass only needs identity.
        private static bool HasRef(List<Heightmap> list, Heightmap h) {
            for (int i = 0; i < list.Count; i++) {
                if (ReferenceEquals(list[i], h)) { return true; }
            }
            return false;
        }

        private static void RemoveRef(List<Heightmap> list, Heightmap h) {
            for (int i = list.Count - 1; i >= 0; i--) {
                if (ReferenceEquals(list[i], h)) {
                    list.RemoveAt(i);
                    return;
                }
            }
        }

        // Sets this zone's shared border vertices to the mean, and pokes each neighbour last left at another value.
        // What the neighbour holds now is no guide: Voxheim, or any mod that writes heights after this fix, never
        // holds the mean, and the two zones rebuilt each other every frame.
        // The mean counts every loaded neighbour, queued to rebuild or not: one that depended on which were queued
        // differed from zone to zone, and in edited towns the zones rebuilt each other hundreds of times a minute.
        private static void Reconcile(Heightmap hmap, Border border, Heightmap[] neighbours, Border[] borders, List<Heightmap> toRebuild) {
            float[] built = border.Built;
            List<float> heights = hmap.m_heights;
            int width = hmap.m_width;
            int pitch = width + 1;
            int slots = s_vertexOfSlot.Length;

            toRebuild.Clear();
            for (int s = 0; s < slots; s++) {
                int v = s_vertexOfSlot[s];
                int x = v % pitch, y = v / pitch;
                float own = built[s];
                float sum = 0f, min = own, max = own;
                int count = 0;

                // The zones that share this vertex, this one included, south to north and west to east: every one
                // of them adds the same values in the same order, so float rounding cannot set them apart.
                for (int dz = y == 0 ? -1 : 0; dz <= (y == width ? 1 : 0); dz++) {
                    for (int dx = x == 0 ? -1 : 0; dx <= (x == width ? 1 : 0); dx++) {
                        float h = own;
                        if (dx != 0 || dz != 0) {
                            int k = (dz + 1) * 3 + dx + 1;
                            if (ReferenceEquals(neighbours[k], null)) { continue; }
                            h = borders[k].Built[s_slotOfVertex[(y - dz * width) * pitch + x - dx * width]];
                        }
                        sum += h;
                        count++;
                        if (h < min) { min = h; }
                        if (h > max) { max = h; }
                    }
                }

                if (count == 1) { continue; }

                // Copies that agree keep the built value exactly; the neighbours may still draw an older mean.
                float mean = min == max ? own : sum / count;
                heights[v] = mean;

                for (int dz = y == 0 ? -1 : 0; dz <= (y == width ? 1 : 0); dz++) {
                    for (int dx = x == 0 ? -1 : 0; dx <= (x == width ? 1 : 0); dx++) {
                        if (dx == 0 && dz == 0) { continue; }
                        int k = (dz + 1) * 3 + dx + 1;
                        Heightmap other = neighbours[k];
                        if (ReferenceEquals(other, null) || HasRef(toRebuild, other) || HasRef(InPass, other)) { continue; }
                        // Its own pass takes this same mean. A paint-only request keeps the meshes, so that one is poked
                        // to make it full.
                        if (other.m_doLateUpdate != 0 && other.m_regenRequest == Heightmap.RegenRequest.Full) { continue; }
                        float left = borders[k].Left[s_slotOfVertex[(y - dz * width) * pitch + x - dx * width]];
                        if (Mathf.Abs(left - mean) > RebuildTolerance) { toRebuild.Add(other); }
                    }
                }
            }

            if (toRebuild.Count > 0 && border.Unsteady >= MaxUnsteadyRebuilds) {
                if (!_loggedUnsteady) {
                    _loggedUnsteady = true;
                    Logger.LogInfo($"Another mod gives the ground different heights each time a zone is rebuilt, so '{FixName}' stops matching the zones around it.");
                }
                return;
            }

            // Delayed like a terrain edit's own rebuild, never nested inside this one.
            for (int i = 0; i < toRebuild.Count; i++) {
                Heightmap other = toRebuild[i];
                Borders[other.GetInstanceID()].Asked = other.m_doLateUpdate == 0;
                other.Poke(1);
            }
        }

        // Rebuilds now each queued neighbour across an edge where this zone's own border just changed, so its record
        // is current when the mean is taken and both draw the new mean this frame. Without it an edit across a seam
        // drew a mean of the new and the old heights for a frame. Regenerate clears the queued rebuild, so it does
        // not run twice.
        private static void RebuildQueuedAcrossSeam(Heightmap hmap, float[] built, Heightmap[] neighbours) {
            int width = hmap.m_width;
            int pitch = width + 1;

            for (int dz = -1; dz <= 1; dz++) {
                for (int dx = -1; dx <= 1; dx++) {
                    if (dx == 0 && dz == 0) { continue; }
                    int k = (dz + 1) * 3 + dx + 1;
                    Heightmap other = neighbours[k];
                    if (ReferenceEquals(other, null) || other.m_doLateUpdate == 0 || HasRef(InPass, other)) { continue; }

                    // The shared vertices: a row or column along an edge, the one corner vertex diagonally.
                    bool changed = false;
                    int count = dx != 0 && dz != 0 ? 1 : pitch;
                    for (int i = 0; i < count && !changed; i++) {
                        int x = dx > 0 ? width : dx < 0 ? 0 : i;
                        int y = dz > 0 ? width : dz < 0 ? 0 : i;
                        int slot = s_slotOfVertex[y * pitch + x];
                        changed = built[slot] != s_previous[slot];
                    }
                    if (!changed) { continue; }

                    // A full rebuild now, as vanilla's own Poke does it; a paint-only request is made full by it.
                    s_level++;
                    try {
                        other.Poke();
                    } finally {
                        s_level--;
                    }

                    // Its saved compiler is not spawned, so that rebuild was of unedited ground and dropped its record.
                    if (!Borders.ContainsKey(other.GetInstanceID())) { neighbours[k] = null; }
                }
            }
        }

        // An edit reads the zone's heights as built, so what it saves is vanilla's and the saved terrain is never
        // changed by this fix.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(TerrainComp), "InternalDoOperation")]
        private static void InternalDoOperationPrefix(TerrainComp __instance, out Swap __state) {
            __state = null;
            if (Enabled == null || !Enabled.Value) { return; }

            Heightmap hmap = __instance.m_hmap;
            if (hmap == null || !Borders.TryGetValue(hmap.GetInstanceID(), out Border border)) { return; }

            List<float> heights = hmap.m_heights;
            int pitch = hmap.m_width + 1;
            if (hmap.m_width != s_tableWidth || heights == null || heights.Count != pitch * pitch) { return; }

            float[] built = border.Built;
            for (int s = 0; s < built.Length; s++) {
                int v = s_vertexOfSlot[s];
                // A height another mod has set since is what the edit would read without this fix.
                if (heights[v] == built[s] || heights[v] != border.Left[s]) { continue; }
                if (__state == null) { __state = new Swap { Map = hmap, Drawn = new float[built.Length] }; }
                __state.Drawn[s] = heights[v];
                __state.Moved.Add(s);
                heights[v] = built[s];
            }
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(TerrainComp), "InternalDoOperation")]
        private static void InternalDoOperationFinalizer(Swap __state) {
            if (__state == null || __state.Map == null) { return; }

            List<float> heights = __state.Map.m_heights;
            foreach (int s in __state.Moved) { heights[s_vertexOfSlot[s]] = __state.Drawn[s]; }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Heightmap), "OnDestroy")]
        private static void OnDestroyPostfix(Heightmap __instance) => Borders.Remove(__instance.GetInstanceID());

        private sealed class Swap {
            internal Heightmap Map;
            internal float[] Drawn;
            internal readonly List<int> Moved = new List<int>();
        }

        // Fills neighbours (and their recorded borders) with the loaded zone heightmaps touching this one that have
        // a recorded border. False when there are none.
        private static bool FindNeighbours(Heightmap hmap, Heightmap[] neighbours, Border[] borders) {
            float size = hmap.m_width * hmap.m_scale;
            Vector3 centre = hmap.transform.position;
            bool any = false;
            for (int dz = -1; dz <= 1; dz++) {
                for (int dx = -1; dx <= 1; dx++) {
                    if (dx == 0 && dz == 0) { continue; }
                    Heightmap other = Neighbour(hmap, centre, size, dx, dz, out Border theirs);
                    if (ReferenceEquals(other, null)) { continue; }
                    int k = (dz + 1) * 3 + dx + 1;
                    neighbours[k] = other;
                    borders[k] = theirs;
                    any = true;
                }
            }
            return any;
        }

        // The loaded zone heightmap of the same size at this offset in zones, when it has a recorded border.
        private static Heightmap Neighbour(Heightmap hmap, Vector3 centre, float size, int dx, int dz, out Border theirs) {
            theirs = null;
            Heightmap other = Heightmap.FindHeightmap(centre + new Vector3(dx * size, 0f, dz * size));
            if (other == null || ReferenceEquals(other, hmap) || other.IsDistantLod) { return null; }
            if (other.m_width != hmap.m_width || other.m_scale != hmap.m_scale) { return null; }

            // Zone heightmaps sit on the grid; anything else is not a neighbour that shares vertices.
            Vector3 offset = other.transform.position - centre;
            if (Mathf.Abs(offset.x - dx * size) > 0.01f || Mathf.Abs(offset.z - dz * size) > 0.01f) { return null; }

            if (!Borders.TryGetValue(other.GetInstanceID(), out theirs)) { return null; }
            if (other.m_heights == null || other.m_heights.Count != hmap.m_heights.Count) {
                theirs = null;
                return null;
            }
            return other;
        }

        private static void EnsureTables(int width) {
            if (width == s_tableWidth) { return; }

            int pitch = width + 1;
            s_slotOfVertex = new int[pitch * pitch];
            List<int> border = new List<int>(4 * width);
            for (int y = 0; y < pitch; y++) {
                for (int x = 0; x < pitch; x++) {
                    int v = y * pitch + x;
                    if (x == 0 || y == 0 || x == width || y == width) {
                        s_slotOfVertex[v] = border.Count;
                        border.Add(v);
                    } else {
                        s_slotOfVertex[v] = -1;
                    }
                }
            }
            s_vertexOfSlot = border.ToArray();

            // Borders recorded at another width index differently.
            Borders.Clear();
            s_tableWidth = width;
        }
    }
}
