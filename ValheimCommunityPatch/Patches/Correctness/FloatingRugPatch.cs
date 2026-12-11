using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Rugs and carpets are drawn a few centimeters above the point they are placed at, so they hover over a flat floor, and a floor or ground drawn higher elsewhere under them shows through.
    // Postfixes on Piece.Awake/OnDestroy, Heightmap.RebuildCollisionMesh and ZNetScene.Update rest a rug's drawn parts on the highest floor drawn anywhere under it once the floors around it stop changing; an UpdatePlacementGhost postfix does the same for the build preview.
    // Rugs lie on the floor with nothing showing through: flat on wood floors and bare ground, on top of iron floors and of the higher of two floors they span.
    // Provenance: Krosshair's Valheim Wire Patches, ported and reworked.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class FloatingRugPatch {
        private const string FixName = "Fix Floating Rugs";
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(FloatingRugPatch),
                ValConfig.SectionCorrectness,
                FixName,
                true,
                "Rugs and carpets lie on the floor instead of hovering a few centimeters above it or having the floor show through.");

            Enabled.SettingChanged += (sender, args) => Reapply();
        }

        private const string WirePatchesGuid = "wire.valheimwirepatches";

        // Close enough to the floor not to flicker against it.
        private const float Gap = 0.002f;

        // How far above or below the rug's own point a floor still counts as under it rather than as a step or
        // a wall, and the furthest a floor piece is drawn from its collider that still counts as its top.
        private const float Reach = 0.05f;

        // Floor pieces are at least a meter across, so a grid this fine finds every one under a rug. The ground
        // is measured at the points where it can be highest instead.
        private const float Spacing = 0.5f;

        // A rug laid on another sits at least this far above it: the lower rug's collider is thicker than that.
        private const float Stacked = 0.001f;

        // Half the diagonal of a 4 x 4 m floor: how far from its own position a piece can reach under a rug.
        private const float PieceReach = 3f;

        // Floors and ground near a rug arrive over several frames while a zone loads, and a terrain collider
        // can be cooked a few frames late; a rug settles once nothing near it has changed for this long.
        private const float Quiet = 0.25f;

        private sealed class Shape {
            // Children of the rug's root that hold renderers, and where the prefab has them.
            public int[] Children;
            public Vector3[] Flat;
            // How far the lowest point of the rug's surface sits above its origin, less the gap. Zero for
            // the straw rug and the bear, which already reach below it.
            public float Drop;
            // Where the floor is measured, in the rug's space, and the furthest of those points from its origin.
            public Vector3[] Samples;
            public float Radius;
            // The rug's rectangle, in its own space. Pelts are cut out of it by their texture, so the whole
            // rectangle is measured.
            public Vector3 Centre;
            public Vector3 Half;
        }

        private sealed class Placed {
            public Piece Rug;
            public Shape Shape;
        }

        // By prefab hash; null for every prefab that is not a rug.
        private static readonly Dictionary<int, Shape> Shapes = new Dictionary<int, Shape>();
        private static readonly Dictionary<Vector2s, List<Placed>> RugsByZone = new Dictionary<Vector2s, List<Placed>>();
        private static float _largestRadius;
        // Rug, and the time from which it may settle.
        private static readonly Dictionary<Piece, float> Pending = new Dictionary<Piece, float>();
        private static readonly List<Piece> Due = new List<Piece>();
        private static readonly Dictionary<Piece, float> Tops = new Dictionary<Piece, float>();
        private static float _best;
        private static readonly RaycastHit[] Hits = new RaycastHit[16];
        private static readonly List<MeshRenderer> Renderers = new List<MeshRenderer>();
        private static int _rayMask;

        // Unequal to every position, so the preview settles on its next update.
        private static readonly Vector3 Unsettled = new Vector3(float.NaN, 0f, 0f);
        private static GameObject _ghost;
        private static Shape _ghostShape;
        private static Vector3 _ghostAt;
        private static Quaternion _ghostTurn;
        private static bool _ghostMoved;

        private static bool? _wireHasRugFix;

        // Wire Patches settles its rugs from a LateUpdate, and back to its own resting place when its
        // setting is off, so the two would overwrite each other whichever way that setting is.
        private static bool Active {
            get {
                if (Enabled == null || !Enabled.Value) { return false; }
                if (_wireHasRugFix == null) {
                    _wireHasRugFix = Chainloader.PluginInfos.TryGetValue(WirePatchesGuid, out PluginInfo info) && info.Instance != null
                        && info.Instance.Config.TryGetEntry("Fixes", "Floating rugs", out ConfigEntry<bool> _);
                    if (_wireHasRugFix.Value) {
                        Logger.LogInfo($"Valheim Wire Patches has its own floating rug fix, so '{FixName}' stands down.");
                    }
                }
                return !_wireHasRugFix.Value;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static void SceneAwakePostfix() {
            Shapes.Clear();
            RugsByZone.Clear();
            Pending.Clear();
            _largestRadius = 0f;
        }

        // Placing, loading and removing a piece near a rug all go through Piece.Awake and OnDestroy.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Piece), "Awake")]
        private static void PieceAwakePostfix(Piece __instance) {
            ZNetView nview = __instance.m_nview;
            if (nview == null || !nview.IsValid()) { return; }

            Shape shape = ShapeOf(nview.GetZDO().GetPrefab());
            if (shape == null) {
                Changed(__instance.transform.position, PieceReach);
                return;
            }
            Vector2s zone = ZoneSystem.GetZone(__instance.transform.position);
            if (!RugsByZone.TryGetValue(zone, out List<Placed> rugs)) {
                rugs = new List<Placed>();
                RugsByZone[zone] = rugs;
            }
            rugs.Add(new Placed { Rug = __instance, Shape = shape });
            if (Active) { Queue(__instance); }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Piece), "OnDestroy")]
        private static void PieceDestroyPostfix(Piece __instance) {
            if (RugsByZone.Count == 0) { return; }
            Vector3 at = __instance.transform.position;
            Vector2s zone = ZoneSystem.GetZone(at);
            if (RugsByZone.TryGetValue(zone, out List<Placed> rugs)) {
                for (int i = 0; i < rugs.Count; i++) {
                    if (!ReferenceEquals(rugs[i].Rug, __instance)) { continue; }
                    rugs.RemoveAt(i);
                    if (rugs.Count == 0) { RugsByZone.Remove(zone); }
                    Pending.Remove(__instance);
                    return;
                }
            }
            Changed(at, PieceReach);
        }

        // Only height changes rebuild the collider; a paint-only change does not.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Heightmap), "RebuildCollisionMesh")]
        private static void GroundChangedPostfix(Heightmap __instance) {
            Changed(__instance.transform.position, __instance.m_width * __instance.m_scale * 0.5f);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZNetScene), "Update")]
        private static void SceneUpdatePostfix() {
            if (Pending.Count == 0 || ZoneSystem.instance == null) { return; }

            float now = Time.unscaledTime;
            foreach (KeyValuePair<Piece, float> entry in Pending) {
                if (entry.Value <= now) { Due.Add(entry.Key); }
            }
            foreach (Piece rug in Due) {
                if (rug == null) {
                    Pending.Remove(rug);
                    continue;
                }
                Vector3 at = rug.transform.position;
                if (!ZoneSystem.instance.IsZoneLoaded(ZoneSystem.GetZone(at)) || !GroundReady(at)) {
                    Pending[rug] = now + Quiet;
                    continue;
                }
                Pending.Remove(rug);
                Shape shape = ShapeOf(rug);
                Settle(rug.transform, shape);
                // A rug's collider can move with it, and a rug laid on it rests on that collider.
                if (shape != null) { Changed(at, shape.Radius, at.y + Stacked); }
            }
            Due.Clear();
        }

        // The build preview has no ZDO, so it is found from the selected prefab and settled whenever it moves.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Player), "UpdatePlacementGhost")]
        private static void GhostPostfix(Player __instance) {
            GameObject ghost = __instance.m_placementGhost;
            // By reference: a destroyed preview compares equal to null.
            if (!ReferenceEquals(ghost, _ghost)) {
                _ghost = ghost;
                _ghostMoved = false;
                _ghostAt = Unsettled;
                GameObject prefab = ghost != null && __instance.m_buildPieces != null ? __instance.m_buildPieces.GetSelectedPrefab() : null;
                _ghostShape = prefab != null ? ShapeOf(prefab.name.GetStableHashCode()) : null;
            }
            if (_ghostShape == null || ghost == null || !ghost.activeSelf) { return; }

            if (!Active) {
                if (_ghostMoved) {
                    Place(ghost.transform, _ghostShape, 0f);
                    _ghostMoved = false;
                    _ghostAt = Unsettled;
                }
                return;
            }

            Transform t = ghost.transform;
            if (t.position == _ghostAt && t.rotation == _ghostTurn) { return; }
            _ghostAt = t.position;
            _ghostTurn = t.rotation;
            Settle(t, _ghostShape);
            _ghostMoved = true;
        }

        private static void Reapply() {
            _ghostAt = Unsettled;
            bool active = Active;
            foreach (List<Placed> rugs in RugsByZone.Values) {
                foreach (Placed placed in rugs) {
                    if (placed.Rug == null) { continue; }
                    if (active) {
                        Queue(placed.Rug);
                    } else {
                        Pending.Remove(placed.Rug);
                        Place(placed.Rug.transform, placed.Shape, 0f);
                    }
                }
            }
        }

        private static void Queue(Piece rug) => Pending[rug] = Time.unscaledTime + Quiet;

        // Queues every rug whose origin is above the given height and whose measured area comes within reach of a
        // change at the given point.
        private static void Changed(Vector3 at, float reach, float above = float.NegativeInfinity) {
            if (RugsByZone.Count == 0 || !Active) { return; }
            float far = reach + _largestRadius;
            Vector2s low = ZoneSystem.GetZone(at - new Vector3(far, 0f, far));
            Vector2s high = ZoneSystem.GetZone(at + new Vector3(far, 0f, far));
            for (int x = low.x; x <= high.x; x++) {
                for (int y = low.y; y <= high.y; y++) {
                    if (!RugsByZone.TryGetValue(new Vector2s(x, y), out List<Placed> rugs)) { continue; }
                    foreach (Placed placed in rugs) {
                        if (placed.Rug == null) { continue; }
                        Vector3 d = placed.Rug.transform.position - at;
                        if (placed.Rug.transform.position.y <= above) { continue; }
                        float within = reach + placed.Shape.Radius;
                        if (Mathf.Abs(d.x) <= within && Mathf.Abs(d.z) <= within) { Queue(placed.Rug); }
                    }
                }
            }
        }

        private static bool GroundReady(Vector3 at) {
            Heightmap heightmap = Heightmap.FindHeightmap(at);
            return heightmap != null && heightmap.m_collider != null && heightmap.m_collider.sharedMesh != null;
        }

        private static Shape ShapeOf(Piece piece) {
            ZNetView nview = piece.m_nview;
            return nview != null && nview.IsValid() ? ShapeOf(nview.GetZDO().GetPrefab()) : null;
        }

        private static Shape ShapeOf(int prefabHash) {
            if (Shapes.TryGetValue(prefabHash, out Shape shape)) { return shape; }
            if (ZNetScene.instance == null) { return null; }
            shape = Measure(ZNetScene.instance.GetPrefab(prefabHash));
            Shapes[prefabHash] = shape;
            if (shape != null) { _largestRadius = Mathf.Max(_largestRadius, shape.Radius); }
            return shape;
        }

        // Only pieces placed by their origin (m_clipEverything) qualify: the game pushes every other
        // piece up until its collider clears the surface, so its drawn height is not the prefab's.
        private static Shape Measure(GameObject prefab) {
            if (prefab == null) { return null; }
            string name = prefab.name;
            if (!name.StartsWith("rug_", StringComparison.Ordinal) && name.IndexOf("carpet", StringComparison.OrdinalIgnoreCase) < 0) {
                return null;
            }
            Piece piece = prefab.GetComponent<Piece>();
            Transform root = prefab.transform;
            if (piece == null || !piece.m_clipEverything || root.GetComponent<MeshRenderer>() != null) { return null; }

            Matrix4x4 toRoot = root.worldToLocalMatrix;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = -min;
            List<int> children = new List<int>();
            for (int c = 0; c < root.childCount; c++) {
                MeshRenderer[] renderers = root.GetChild(c).GetComponentsInChildren<MeshRenderer>(true);
                if (renderers.Length == 0) { continue; }
                children.Add(c);
                foreach (MeshRenderer r in renderers) {
                    MeshFilter filter = r.GetComponent<MeshFilter>();
                    if (!IsRugSurface(r) || filter == null || filter.sharedMesh == null) { continue; }
                    Encapsulate(toRoot * r.transform.localToWorldMatrix, filter.sharedMesh.bounds, ref min, ref max);
                }
            }
            if (min.y == float.MaxValue) { return null; }

            Vector3[] flat = new Vector3[children.Count];
            for (int i = 0; i < flat.Length; i++) { flat[i] = root.GetChild(children[i]).localPosition; }
            Vector3 centre = new Vector3((min.x + max.x) * 0.5f, 0f, (min.z + max.z) * 0.5f);
            Vector3 half = new Vector3(max.x - min.x, 0f, max.z - min.z) * 0.5f;
            Vector3[] samples = Grid(centre, half);
            float radius = 0f;
            foreach (Vector3 p in samples) { radius = Mathf.Max(radius, p.magnitude); }
            return new Shape {
                Children = children.ToArray(),
                Flat = flat,
                Drop = Mathf.Max(0f, min.y - Gap),
                Samples = samples,
                Radius = radius,
                Centre = centre,
                Half = half,
            };
        }

        // The jute carpets' loose strands use the vegetation shader and are moved with the carpet but not
        // measured. The hare rug is drawn with the creature shader.
        private static bool IsRugSurface(MeshRenderer r) {
            Material m = r.sharedMaterial;
            string shader = m != null && m.shader != null ? m.shader.name : null;
            return shader == "Custom/Rug" || shader == "Custom/Creature";
        }

        private static void Encapsulate(Matrix4x4 toRoot, Bounds b, ref Vector3 min, ref Vector3 max) {
            for (int i = 0; i < 8; i++) {
                Vector3 corner = toRoot.MultiplyPoint3x4(new Vector3(
                    (i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z));
                min = Vector3.Min(min, corner);
                max = Vector3.Max(max, corner);
            }
        }

        // The rug's own point, where the game placed it, and a grid over its rectangle, edges included.
        private static Vector3[] Grid(Vector3 centre, Vector3 half) {
            int nx = Mathf.CeilToInt(half.x * 2f / Spacing) + 1;
            int nz = Mathf.CeilToInt(half.z * 2f / Spacing) + 1;
            Vector3[] points = new Vector3[nx * nz + 1];
            for (int i = 0; i < nx; i++) {
                for (int j = 0; j < nz; j++) {
                    float fx = nx == 1 ? 0f : i * 2f / (nx - 1) - 1f;
                    float fz = nz == 1 ? 0f : j * 2f / (nz - 1) - 1f;
                    points[i * nz + j] = new Vector3(centre.x + half.x * fx, 0f, centre.z + half.z * fz);
                }
            }
            return points;
        }

        private static void Settle(Transform root, Shape shape) {
            if (shape == null) { return; }
            float? surface = Surface(root, shape);
            Place(root, shape, surface.HasValue ? surface.Value - root.position.y - shape.Drop : 0f);
        }

        // Rugs never tilt (m_notOnTiltingSurface, a Y-only build rotation), so world up is the rug's up.
        private static void Place(Transform root, Shape shape, float shift) {
            Vector3 up = root.InverseTransformVector(new Vector3(0f, shift, 0f));
            int[] children = shape.Children;
            for (int i = 0; i < children.Length; i++) {
                if (children[i] < root.childCount) { root.GetChild(children[i]).localPosition = shape.Flat[i] + up; }
            }
        }

        // The highest surface drawn under the rug within Reach of its own height; null when there is none,
        // and the rug keeps the game's height.
        private static float? Surface(Transform root, Shape shape) {
            if (_rayMask == 0) {
                _rayMask = LayerMask.GetMask("Default", "static_solid", "Default_small", "piece", "piece_nonsolid", "terrain", "vehicle");
            }
            _best = float.MinValue;
            foreach (Vector3 sample in shape.Samples) { Sample(root, shape, root.TransformPoint(sample)); }
            GroundPeaks(root, shape);
            Tops.Clear();
            return _best == float.MinValue ? (float?)null : _best;
        }

        private static void Sample(Transform root, Shape shape, Vector3 at) {
            int count = Physics.RaycastNonAlloc(at + Vector3.up * Reach, Vector3.down, Hits, Reach * 2f, _rayMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++) {
                Collider hit = Hits[i].collider;
                if (hit.transform.IsChildOf(root)) { continue; }
                _best = Mathf.Max(_best, Drawn(hit, Hits[i].point, root.position.y, shape));
            }
        }

        private static readonly Vector3[] Corners = new Vector3[4];

        // The ground's collider is flat between its vertices, and every zone's vertices lie on one grid whose squares
        // are split along x + z (Heightmap.RebuildCollisionMesh). Its highest point under the rug is therefore at a
        // vertex inside the rug's rectangle or where an edge of the rectangle crosses a grid line or a split. Ground
        // that rises past Reach there is a slope no flat rug can lie on, and like a step it does not count.
        private static void GroundPeaks(Transform root, Shape shape) {
            Heightmap heightmap = Heightmap.FindHeightmap(root.position);
            if (heightmap == null || heightmap.m_scale <= 0f) { return; }
            float scale = heightmap.m_scale;
            Vector3 origin = heightmap.transform.position - new Vector3(1f, 0f, 1f) * (heightmap.m_width * scale * 0.5f);
            float y = root.position.y;

            Vector3 c = shape.Centre, h = shape.Half;
            Corners[0] = new Vector3(c.x - h.x, 0f, c.z - h.z);
            Corners[1] = new Vector3(c.x + h.x, 0f, c.z - h.z);
            Corners[2] = new Vector3(c.x + h.x, 0f, c.z + h.z);
            Corners[3] = new Vector3(c.x - h.x, 0f, c.z + h.z);
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < 4; i++) {
                Vector3 w = root.TransformPoint(Corners[i]);
                Corners[i] = new Vector3((w.x - origin.x) / scale, 0f, (w.z - origin.z) / scale);
                minX = Mathf.Min(minX, Corners[i].x); maxX = Mathf.Max(maxX, Corners[i].x);
                minZ = Mathf.Min(minZ, Corners[i].z); maxZ = Mathf.Max(maxZ, Corners[i].z);
            }

            for (int x = Mathf.CeilToInt(minX); x <= Mathf.FloorToInt(maxX); x++) {
                for (int z = Mathf.CeilToInt(minZ); z <= Mathf.FloorToInt(maxZ); z++) {
                    Vector3 vertex = new Vector3(origin.x + x * scale, y, origin.z + z * scale);
                    Vector3 local = root.InverseTransformPoint(vertex);
                    if (Mathf.Abs(local.x - c.x) <= h.x && Mathf.Abs(local.z - c.z) <= h.z) { Sample(root, shape, vertex); }
                }
            }

            for (int i = 0; i < 4; i++) {
                Vector3 a = Corners[i], b = Corners[(i + 1) & 3];
                Crossings(root, shape, origin, scale, y, a, b, a.x, b.x);
                Crossings(root, shape, origin, scale, y, a, b, a.z, b.z);
                Crossings(root, shape, origin, scale, y, a, b, a.x + a.z, b.x + b.z);
            }
        }

        // Samples the edge from a to b, in grid units, wherever the value going from va to vb crosses a whole number.
        private static void Crossings(Transform root, Shape shape, Vector3 origin, float scale, float y, Vector3 a, Vector3 b, float va, float vb) {
            if (va == vb) { return; }
            for (int k = Mathf.CeilToInt(Mathf.Min(va, vb)); k <= Mathf.FloorToInt(Mathf.Max(va, vb)); k++) {
                Vector3 g = Vector3.Lerp(a, b, (k - va) / (vb - va));
                Sample(root, shape, new Vector3(origin.x + g.x * scale, y, origin.z + g.z * scale));
            }
        }

        // How high what a ray hit is drawn. Where that cannot be told, the height the game would give the rug there.
        private static float Drawn(Collider hit, Vector3 point, float rugY, Shape shape) {
            if (hit.TryGetComponent(out Heightmap heightmap)) {
                return RaisedGround(heightmap, point) ? point.y + shape.Drop : point.y;
            }
            Piece piece = hit.GetComponentInParent<Piece>();
            if (piece == null) { return point.y + shape.Drop; }
            // A rug below this one is under it at its collider; one laid on top of it is not under it at all.
            if (ShapeOf(piece) != null) { return piece.transform.position.y < rugY - Stacked ? point.y : float.MinValue; }
            if (!Tops.TryGetValue(piece, out float top)) {
                top = DrawnTop(piece);
                Tops[piece] = top;
            }
            // Stairs, braziers and the like are drawn well above where they are stood on.
            return Mathf.Abs(top - point.y) <= Reach ? top : point.y + shape.Drop;
        }

        // With tessellation on, the terrain shader draws unpainted Mountain and Deep North ground and all
        // Ashlands ground about 10 cm above its collider; elsewhere it draws the ground where it is. On
        // raised ground a rug keeps the game's height.
        private static bool RaisedGround(Heightmap heightmap, Vector3 point) {
            if (!Shader.IsKeywordEnabled("TESSELATION_ON")) { return false; }
            Heightmap.Biome biome = heightmap.GetBiome(point);
            return biome == Heightmap.Biome.Mountain || biome == Heightmap.Biome.DeepNorth || biome == Heightmap.Biome.AshLands;
        }

        // Renderers the building renderer merged are hidden with forceRenderingOff, which keeps their bounds.
        // Snow on a floor is left out: it may cover the rug, and its bounds are stretched well above it.
        private static float DrawnTop(Piece piece) {
            WearNTear wear = piece.GetComponent<WearNTear>();
            float top = float.MinValue;
            piece.GetComponentsInChildren(false, Renderers);
            foreach (MeshRenderer r in Renderers) {
                if (!r.enabled) { continue; }
                if (wear != null && (ReferenceEquals(r, wear.m_snow) || ReferenceEquals(r, wear.m_snowWorn) || ReferenceEquals(r, wear.m_snowBroken))) {
                    continue;
                }
                top = Mathf.Max(top, r.bounds.max.y);
            }
            Renderers.Clear();
            return top;
        }
    }
}
