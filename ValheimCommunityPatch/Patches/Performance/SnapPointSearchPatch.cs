using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Snap Point Search: while a piece is held, every frame collects the snap points of all pieces within 10 m, once per collider.
    // Prefixes Piece.GetSnapPoints during Player.FindClosestSnapPoints to pick the few points in snapping reach from a kept list.
    // Building in a dense base costs far less per frame, and pieces snap to the same places.
    // Krosshair (ValheimWirePatches) reported the cost and first narrowed the search to pieces within reach.
    [PatchSide(Side.Client)]
    [ModDisableable]
    internal static class SnapPointSearchPatch {
        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(SnapPointSearchPatch));

        // How far the held piece can move before the list is collected again.
        private const float Slack = 4f;

        // Catches what no hook reports: colliders switched on later, snap points added to a standing piece.
        private const float RefreshSeconds = 1f;

        // The game treats a piece within 0.05 m of the snapped position as already standing there.
        private const float OverlapDistance = 0.05f;
        private const float Rounding = 0.01f;

        private sealed class Known {
            internal Piece Piece;
            internal Transform Transform;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal int Children = -1;
            internal bool CanMove;
            internal float Reach;
            internal readonly List<Transform> Snaps = new List<Transform>();
            internal readonly List<Vector3> SnapPositions = new List<Vector3>();
        }

        // Reading a piece's snap points is most of the cost, so a new list takes the pieces it can from the last one.
        private static readonly List<Known> Nearby = new List<Known>();
        private static readonly Dictionary<Piece, Known> NearbyByPiece = new Dictionary<Piece, Known>(ReferenceComparer.Instance);
        private static Dictionary<Collider, Known> _owners = new Dictionary<Collider, Known>(ReferenceComparer.Instance);
        private static Dictionary<Collider, Known> _lastOwners = new Dictionary<Collider, Known>(ReferenceComparer.Instance);
        private static Collider[] _colliders = new Collider[2048];
        private static Vector3 _center;
        private static float _radius;
        private static float _collectedAt;
        private static bool _stale = true;

        // The held piece's snap points; null outside the held piece's own search, so other callers get the game's.
        private static List<Transform> _held;
        private static float _snapDistance;
        private static Vector3[] _heldPositions = new Vector3[16];

        internal static void OnWorldClosed() {
            Nearby.Clear();
            NearbyByPiece.Clear();
            _owners.Clear();
            _stale = true;
        }

        [HarmonyPatch(typeof(Player), "FindClosestSnapPoints")]
        internal static class SearchHook {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(Player __instance, float maxSnapDistance) {
                if (ApiSwitch.Off) { return; }

                _held = __instance.m_tempSnapPoints1;
                _snapDistance = maxSnapDistance;
            }

            [HarmonyFinalizer]
            private static void Finalizer() => _held = null;
        }

        [HarmonyPatch(typeof(Piece), "Awake")]
        internal static class PieceHook {
            // A removed piece needs no hook: its entry reads as null.
            [HarmonyPostfix]
            private static void Postfix(Piece __instance) {
                if (_stale) { return; }

                float near = _radius + Slack;
                _stale = (__instance.transform.position - _center).sqrMagnitude < near * near;
            }
        }

        [HarmonyPatch(typeof(Piece), nameof(Piece.GetSnapPoints),
            typeof(Vector3), typeof(float), typeof(List<Transform>), typeof(List<Piece>))]
        internal static class CollectHook {
            [HarmonyPrefix]
            private static bool Prefix(Vector3 point, float radius, List<Transform> points, List<Piece> pieces) {
                if (_held == null) { return true; }

                int held = _held.Count;
                if (held == 0) { return false; }

                if (_heldPositions.Length < held) { _heldPositions = new Vector3[held * 2]; }
                Vector3 min = Vector3.positiveInfinity;
                Vector3 max = Vector3.negativeInfinity;
                float heldReach = 0f;
                for (int i = 0; i < held; i++) {
                    Vector3 at = _held[i].position;
                    _heldPositions[i] = at;
                    min = Vector3.Min(min, at);
                    max = Vector3.Max(max, at);
                    heldReach = Mathf.Max(heldReach, Vector3.Distance(at, point));
                }

                float snap = _snapDistance + Rounding;
                Vector3 margin = new Vector3(snap, snap, snap);
                min -= margin;
                max += margin;

                // At least the game's radius, and further for a held piece whose own snap points reach past it.
                float needed = Mathf.Max(radius, heldReach + snap);
                if (_stale || Time.unscaledTime - _collectedAt > RefreshSeconds ||
                    Vector3.Distance(point, _center) + needed > _radius) {
                    Collect(point, needed + Slack);
                }

                float overlap = snap + OverlapDistance;
                float near = heldReach + overlap;
                foreach (Known known in Nearby) {
                    Vector3 position = known.Position;
                    if (known.CanMove) {
                        if (known.Piece == null) { continue; }
                        position = known.Transform.position;
                    }

                    float distance = (position - point).sqrMagnitude;
                    float reach = near + known.Reach;
                    if (distance > reach * reach || known.Piece == null) { continue; }

                    bool matters = distance <= overlap * overlap;
                    for (int i = 0; i < known.Snaps.Count; i++) {
                        Transform snapPoint = known.Snaps[i];
                        Vector3 at = known.SnapPositions[i];
                        if (known.CanMove) {
                            if (snapPoint == null) { continue; }
                            at = snapPoint.position;
                        }

                        if (at.x < min.x || at.x > max.x || at.y < min.y || at.y > max.y || at.z < min.z || at.z > max.z ||
                            !InReach(at, held, snap * snap) || snapPoint == null) {
                            continue;
                        }

                        points.Add(snapPoint);
                        matters = true;
                    }

                    if (matters) { pieces.Add(known.Piece); }
                }

                return false;
            }
        }

        private static bool InReach(Vector3 at, int held, float snapSquared) {
            for (int i = 0; i < held; i++) {
                if ((_heldPositions[i] - at).sqrMagnitude <= snapSquared) { return true; }
            }

            return false;
        }

        private static void Collect(Vector3 center, float radius) {
            _center = center;
            _radius = radius;
            _collectedAt = Time.unscaledTime;
            _stale = false;
            Nearby.Clear();
            NearbyByPiece.Clear();
            (_owners, _lastOwners) = (_lastOwners, _owners);

            // A full buffer drops colliders at random; the game's own stops at 2000.
            int count;
            while ((count = Physics.OverlapSphereNonAlloc(center, radius, _colliders, Piece.s_pieceRayMask)) == _colliders.Length) {
                _colliders = new Collider[_colliders.Length * 2];
            }

            for (int i = 0; i < count; i++) {
                Collider collider = _colliders[i];
                if (!_lastOwners.TryGetValue(collider, out Known known) || known.Piece == null) {
                    Piece piece = collider.GetComponentInParent<Piece>();
                    if (piece == null) { continue; }
                    if (!NearbyByPiece.TryGetValue(piece, out known)) {
                        known = new Known { Piece = piece, Transform = piece.transform };
                    }
                }

                _owners[collider] = known;
                if (NearbyByPiece.ContainsKey(known.Piece)) { continue; }

                NearbyByPiece.Add(known.Piece, known);
                Nearby.Add(known);
                // Carts, ships and mods' moving bases; a placed piece otherwise stands still at the scene root.
                known.CanMove = collider.attachedRigidbody != null || known.Transform.parent != null;
                Read(known);
            }

            _lastOwners.Clear();
            Array.Clear(_colliders, 0, count);
        }

        private static void Read(Known known) {
            known.Transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
            int children = known.Transform.childCount;
            if (children == known.Children && position.Equals(known.Position) && rotation.Equals(known.Rotation)) { return; }

            known.Position = position;
            known.Rotation = rotation;
            known.Children = children;
            known.Reach = 0f;
            known.Snaps.Clear();
            known.SnapPositions.Clear();
            known.Piece.GetSnapPoints(known.Snaps);
            foreach (Transform snapPoint in known.Snaps) {
                Vector3 at = snapPoint.position;
                known.SnapPositions.Add(at);
                known.Reach = Mathf.Max(known.Reach, Vector3.Distance(at, position));
            }
        }
    }
}
