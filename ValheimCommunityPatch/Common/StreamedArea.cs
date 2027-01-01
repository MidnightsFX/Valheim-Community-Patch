#pragma warning disable IDE0130
namespace ValheimCommunityPatch {
#pragma warning restore IDE0130

    /// <summary>Where a zone lies in the area the game keeps loaded around a center zone.</summary>
    internal enum StreamBand {
        Outside,

        /// <summary>Only objects flagged Distant are loaded here.</summary>
        Distant,

        Near,
    }

    /// <summary>The area ZDOMan.FindSectorObjects collects objects from, as a test per zone.</summary>
    internal readonly struct StreamedArea {
        private readonly Vector2s _center;
        private readonly bool _classic;
        private readonly int _near;
        private readonly int _full;
        private readonly float _nearRadiusSq;
        private readonly float _fullRadiusSq;

        // FindSectorObjects gates each zone on ZoneSystem.ZonesWithinRadius, which is a disc, not a
        // box - except on the classic distance, whose loops take the whole square. That test
        // compares world distance against (radius + 0.5 or 0.8) zone sizes, and GetZonePos lays zone
        // centers on a 64 m grid, so it reduces exactly to a comparison of zone deltas against these
        // radii. The scale factor is 1 in vanilla and keeps the reduction exact if anything ever
        // changes the zone size.
        internal StreamedArea(Vector2s center, SimulationDistance distance, float zoneSize) {
            _center = center;
            _classic = distance.IsClassic;
            _near = distance.NearSimulationDistance;
            _full = distance.TotalSimulationDistance;

            float scale = zoneSize / 64f;
            float nearRadius = (_near + 0.5f) * scale;
            float fullRadius = (_full + 0.8f) * scale;
            _nearRadiusSq = nearRadius * nearRadius;
            _fullRadiusSq = fullRadius * fullRadius;
        }

        internal StreamBand BandOf(Vector2s zone) {
            int dx = zone.x - _center.x;
            int dy = zone.y - _center.y;

            if (_classic) {
                if (dx < 0) { dx = -dx; }
                if (dy < 0) { dy = -dy; }

                int ring = dx > dy ? dx : dy;
                return ring <= _near ? StreamBand.Near : ring <= _full ? StreamBand.Distant : StreamBand.Outside;
            }

            int distanceSq = dx * dx + dy * dy;
            return distanceSq < _nearRadiusSq ? StreamBand.Near
                : distanceSq < _fullRadiusSq ? StreamBand.Distant
                : StreamBand.Outside;
        }
    }
}
