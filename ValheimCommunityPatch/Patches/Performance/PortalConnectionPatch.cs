using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Portal Connection Scan: Game.ConnectPortals rescans every portal for each unconnected one every 5 s, forever.
    // Prefixes ConnectPortals with one pass that buckets unconnected portals by tag and links pairs with SetConnection.
    // Portal pairing costs the server one linear pass, however many portals the world holds.
    // Provenance: ComfyMods/BetterServerPortals (GPL-3.0, redseiko), without its random-portal feature.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(Game))]
    internal static class PortalConnectionPatch {
        private static readonly Dictionary<string, List<ZDO>> UnconnectedByTag = new Dictionary<string, List<ZDO>>();
        private static readonly Stack<List<ZDO>> ListPool = new Stack<List<ZDO>>();

        private static Game _checkedFor;
        private static bool _standDown;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(PortalConnectionPatch));

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(Game.ConnectPortals))]
        private static bool ConnectPortalsPrefix(Game __instance, bool __runOriginal) {
            if (!__runOriginal) { return false; }
            if (ApiSwitch.Off || StandDown(__instance)) { return true; }

            ZDOMan zdoMan = ZDOMan.instance;
            if (zdoMan == null) { return true; }

            // A portal removed since the last pass leaves its pooled ZDO here, perhaps as another object by now.
            __instance.m_currentlyConnectingPortals.RemoveAll(IsStale);
            __instance.ClearCurrentlyConnectingPortals();

            ConnectPortals(__instance, zdoMan);
            return false;
        }

        private static bool IsStale(Game.ConnectingPortals pair) => !IsPortal(pair.PortalA) || !IsPortal(pair.PortalB);

        private static bool IsPortal(ZDO zdo) =>
            ReferenceEquals(ZDOMan.instance.GetZDO(zdo.m_uid), zdo) && Game.instance.PortalPrefabHash.Contains(zdo.GetPrefab());

        // A replacement would silently skip another mod's pairing rules (ZenPortal keeps untagged
        // portals apart and allows one pair per tag), so vanilla's pass runs when any mod patches
        // a helper vanilla calls and this pass does not. Prefixes and postfixes on ConnectPortals
        // still run around the replacement, so only its transpilers count. Asked once per Game,
        // on its first pass, when every mod has patched.
        private static bool StandDown(Game game) {
            if (ReferenceEquals(game, _checkedFor)) { return _standDown; }
            _checkedFor = game;

            SortedSet<string> owners = new SortedSet<string>(StringComparer.Ordinal);
            AddOtherOwners(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.ConnectPortals)), owners, transpilersOnly: true);

            AddOtherOwners(AccessTools.DeclaredMethod(typeof(ZDOMan), nameof(ZDOMan.GetPortalList)), owners);
            AddOtherOwners(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.FindRandomUnconnectedPortal)), owners);
            AddOtherOwners(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.IsCurrentlyConnectingPortal)), owners);
            AddOtherOwners(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.AddToCurrentlyConnectingPortals)), owners);

            _standDown = owners.Count > 0;
            if (_standDown) {
                FixRegistry.MarkStoodDown(typeof(PortalConnectionPatch));
                Logger.LogInfo(
                    $"Portal pairing is changed by {string.Join(", ", owners)}, so 'Fix Portal Connection " +
                    "Scan' stands down and the game's own pairing runs with that mod's rules.");
            }

            return _standDown;
        }

        private static void AddOtherOwners(MethodBase method, ISet<string> owners, bool transpilersOnly = false) {
            // Fully qualified: HarmonyLib.Patches collides with this mod's Patches namespace.
            HarmonyLib.Patches info = method == null ? null : Harmony.GetPatchInfo(method);
            if (info == null) { return; }

            if (!transpilersOnly) {
                foreach (string owner in info.Owners) {
                    if (owner != ValheimCommunityPatch.PluginGUID) { owners.Add(owner); }
                }
                return;
            }

            foreach (Patch patch in info.Transpilers) {
                if (patch.owner != ValheimCommunityPatch.PluginGUID) { owners.Add(patch.owner); }
            }
        }

        private static void ConnectPortals(Game game, ZDOMan zdoMan) {
            ClearCaches();

            CollectUnconnected(game, zdoMan);
            int connected = PairByTag(game);

            ClearCaches();

            if (connected > 0) {
                Logger.LogInfo($"Connected {connected} portal(s).");
            }
        }

        // Reads m_portalObjects because ZDOMan.GetPortalList copies every portal in the world on each call.
        private static void CollectUnconnected(Game game, ZDOMan zdoMan) {
            foreach (KeyValuePair<ZoneSystem.SectorIndex, List<ZDO>> sector in zdoMan.m_portalObjects) {
                List<ZDO> portals = sector.Value;
                if (portals == null) { continue; }

                for (int i = 0; i < portals.Count; i++) {
                    ZDO portal = portals[i];
                    if (portal == null) { continue; }

                    string tag = portal.GetString(ZDOVars.s_tag);
                    ZDOID targetId = portal.GetConnectionZDOID(ZDOExtraData.ConnectionType.Portal);

                    if (!targetId.IsNone()) {
                        zdoMan.m_objectsByID.TryGetValue(targetId, out ZDO target);
                        // The half-connection check is vanilla's: a target that points nowhere
                        // leaves this portal linked to a portal that will pair with someone else.
                        if (target != null
                            && target.GetString(ZDOVars.s_tag) == tag
                            && !target.GetConnectionZDOID(ZDOExtraData.ConnectionType.Portal).IsNone()) {
                            continue;
                        }

                        // A connected owner is asked to clear its portal, which can pair again once it has.
                        game.SetConnection(portal, ZDOID.None);
                        if (!IsUnconnected(portal)) { continue; }
                    }

                    Bucket(tag).Add(portal);
                }
            }
        }

        private static int PairByTag(Game game) {
            int connected = 0;

            foreach (KeyValuePair<string, List<ZDO>> group in UnconnectedByTag) {
                List<ZDO> candidates = group.Value;
                for (int i = 0; i + 1 < candidates.Count; i += 2) {
                    Connect(game, candidates[i], candidates[i + 1]);
                    connected++;
                }
            }

            return connected;
        }

        private static List<ZDO> Bucket(string tag) {
            if (UnconnectedByTag.TryGetValue(tag, out List<ZDO> list)) { return list; }

            list = ListPool.Count > 0 ? ListPool.Pop() : new List<ZDO>();
            UnconnectedByTag.Add(tag, list);
            return list;
        }

        // The game's own SetConnection asks a connected owner to write its portal. Taking ownership here instead
        // would drop the tag edit or removal that player makes before the server hands the portal back.
        private static void Connect(Game game, ZDO a, ZDO b) {
            game.SetConnection(a, b.m_uid);
            game.SetConnection(b, a.m_uid);

            // The next pass forces a link its owner did not write.
            if (IsUnconnected(a) || IsUnconnected(b)) { game.AddToCurrentlyConnectingPortals(a, b); }
        }

        private static bool IsUnconnected(ZDO portal) =>
            portal.GetConnectionZDOID(ZDOExtraData.ConnectionType.Portal).IsNone();

        private static void ClearCaches() {
            foreach (KeyValuePair<string, List<ZDO>> group in UnconnectedByTag) {
                group.Value.Clear();
                ListPool.Push(group.Value);
            }

            UnconnectedByTag.Clear();
        }
    }
}
