using System;
using System.Reflection;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace ValheimCommunityPatch.Patches.Correctness {
    // A station feed RPC that arrives after an owner change or once full is dropped, destroying the item already taken.
    // Prefixes on six smelter, fireplace, cooking station and fermenter handlers drop the item back and skip vanilla.
    // Players get a rejected item back at their feet, or beside the station, instead of losing it.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class StationRefundPatch {
        internal static FixToggle Enabled;

        private const string FixName = "Refund Rejected Station Items";

        // Also named by the plugin's soft dependency, which loads it first so Prepare can see it.
        internal const string AutomaticFuelGuid = "TastyChickenLegs.AutomaticFuel";

        private static bool _loggedStandDown;

        private const string NotOwner = "this peer no longer owns it";
        private const string Full = "it is full";
        private const string NotAccepted = "it does not accept that item";

        private static readonly MethodInfo HandleRoutedRpcMethod = AccessTools.Method(
            typeof(ZNetView), nameof(ZNetView.HandleRoutedRPC), new[] { typeof(ZRoutedRpc.RoutedRPCData) });

        // Without the dispatch hook no message ever looks addressed here and nothing is refunded,
        // which is the safe failure; the check exists so that failure is logged rather than silent.
        private static readonly HookHealth Health = new HookHealth(
            typeof(StationRefundPatch),
            FixName, () => PatchHelper.HasHook(HandleRoutedRpcMethod, typeof(StationRefundPatch)));

        // The peer the message being dispatched was addressed to. Zero between dispatches, which is
        // also the value of a broadcast, and neither is ever refunded: a message to an unowned
        // station reaches every peer, and one refund each would duplicate the item.
        private static long _target;

        private static Func<ZNetView, long, bool> _handlers;

        internal static void AddHandler(Func<ZNetView, long, bool> handler) => _handlers += handler;

        internal static void RemoveHandler(Func<ZNetView, long, bool> handler) => _handlers -= handler;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(StationRefundPatch),
                ValConfig.SectionCorrectness,
                FixName,
                true,
                "Drops an item back at the player when a smelter, kiln, fireplace, cooking station or " +
                "fermenter rejects it on arrival, instead of destroying it; inactive with AutomaticFuel.");
        }

        // AutomaticFuel refuels a fire from every game near it. Each game sends its own message for the same log,
        // and the fire has room for only one, so refunding the others would create items from nothing.
        [HarmonyPrepare]
        private static bool Prepare() {
            if (!Chainloader.PluginInfos.ContainsKey(AutomaticFuelGuid)) { return true; }

            if (!_loggedStandDown) {
                _loggedStandDown = true;
                Logger.LogWarning(
                    $"'{FixName}' is disabled because AutomaticFuel is loaded. It can feed a fire the same item " +
                    "more than once, so refunding would create items from nothing. Item loss when using " +
                    "fermenters, ovens and cooking stations is likely in multiplayer.");
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ZNetView), nameof(ZNetView.HandleRoutedRPC), typeof(ZRoutedRpc.RoutedRPCData))]
        private static void HandleRoutedRpcPrefix(ZRoutedRpc.RoutedRPCData rpcData, out long __state) {
            // Saved and restored because a handler can dispatch a further RPC locally.
            __state = _target;
            _target = rpcData == null ? 0L : rpcData.m_targetPeerID;
        }

        // A finalizer, so a handler that throws cannot leave the next message looking addressed here.
        [HarmonyFinalizer]
        [HarmonyPatch(typeof(ZNetView), nameof(ZNetView.HandleRoutedRPC), typeof(ZRoutedRpc.RoutedRPCData))]
        private static void HandleRoutedRpcFinalizer(long __state) => _target = __state;

        /// <summary>True when the fix is on and the message being dispatched named this peer alone.</summary>
        private static bool Armed(ZNetView nview) {
            if (Enabled == null || !Enabled.Value) { return false; }
            if (nview == null || !nview.IsValid()) { return false; }
            if (!Health.Healthy) { return false; }

            return _target != 0L && _target == ZDOMan.GetSessionID();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Smelter), "RPC_AddOre")]
        private static bool SmelterAddOrePrefix(Smelter __instance, long sender, string name, bool cheated) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview)) { return true; }

            string why = !nview.IsOwner() ? NotOwner : !__instance.IsItemAllowed(name) ? NotAccepted : null;
            if (why == null) { return true; }

            Refund(__instance, nview, Prefab(name), cheated, sender, why);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Smelter), "RPC_AddFuel")]
        private static bool SmelterAddFuelPrefix(Smelter __instance, long sender) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview) || nview.IsOwner()) { return true; }

            Refund(__instance, nview, Prefab(__instance.m_fuelItem), false, sender, NotOwner);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Fireplace), "RPC_AddFuel")]
        private static bool FireplaceAddFuelPrefix(Fireplace __instance, long sender) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview)) { return true; }

            string why = !nview.IsOwner() ? NotOwner
                : Mathf.CeilToInt(nview.GetZDO().GetFloat(ZDOVars.s_fuel)) >= __instance.m_maxFuel ? Full
                : null;
            if (why == null) { return true; }

            Refund(__instance, nview, Prefab(__instance.m_fuelItem), false, sender, why);
            return false;
        }

        // The item handler has no owner check in vanilla: a peer that is not the owner writes the slot into its own
        // copy of the ZDO, which the owner's next update replaces. Skipping it here stops that write, so handing the
        // item back cannot duplicate it.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CookingStation), "RPC_AddItem")]
        private static bool CookingStationAddItemPrefix(CookingStation __instance, long sender, string itemName, bool cheated) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview)) { return true; }

            string why = !nview.IsOwner() ? NotOwner
                : !__instance.IsItemAllowed(itemName) ? NotAccepted
                : __instance.GetFreeSlot() == -1 ? Full
                : null;
            if (why == null) { return true; }

            Refund(__instance, nview, Prefab(itemName), cheated, sender, why);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CookingStation), "RPC_AddFuel")]
        private static bool CookingStationAddFuelPrefix(CookingStation __instance, long sender) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview) || nview.IsOwner()) { return true; }

            Refund(__instance, nview, Prefab(__instance.m_fuelItem), false, sender, NotOwner);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Fermenter), "RPC_AddItem")]
        private static bool FermenterAddItemPrefix(Fermenter __instance, long sender, int nameHash, bool cheated) {
            ZNetView nview = __instance.m_nview;
            if (!Armed(nview)) { return true; }

            string why = !nview.IsOwner() ? NotOwner
                : __instance.GetStatus() != Fermenter.Status.Empty ? Full
                : !__instance.IsItemAllowed(nameHash) ? NotAccepted
                : null;
            if (why == null) { return true; }

            Refund(__instance, nview, Prefab(nameHash), cheated, sender, why);
            return false;
        }

        private static GameObject Prefab(string name) => ZNetScene.instance == null ? null : ZNetScene.instance.GetPrefab(name);

        private static GameObject Prefab(int hash) => ZNetScene.instance == null ? null : ZNetScene.instance.GetPrefab(hash);

        private static GameObject Prefab(ItemDrop item) => item == null ? null : item.gameObject;

        /// <summary>
        /// Spawns one <paramref name="prefab"/> for the sender, the way a destroyed station drops its
        /// contents: at the sender's feet when their character is loaded here, else beside the station.
        /// </summary>
        private static void Refund(MonoBehaviour station, ZNetView nview, GameObject prefab, bool cheated, long sender, string why) {
            if (prefab == null || prefab.GetComponent<ItemDrop>() == null) {
                Logger.LogDebug($"{FixName}: {station.name} rejected an item because {why}, but no item prefab matches it, so nothing was refunded.");
                return;
            }

            if (why == NotOwner && ReturnedByAnotherMod(nview, sender)) {
                Logger.LogDebug($"{FixName}: {station.name} rejected {prefab.name} from peer {sender} because {why}; another mod returns it.");
                return;
            }

            Player player = FindPlayer(sender);
            Vector3 origin = player != null ? player.transform.position : station.transform.position;
            Vector3 position = origin + Vector3.up + Random.insideUnitSphere * 0.3f;
            Quaternion rotation = Quaternion.Euler(0f, Random.Range(0, 360), 0f);

            ItemDrop drop = Object.Instantiate(prefab, position, rotation).GetComponent<ItemDrop>();
            drop.m_itemData.m_stack = 1;
            ItemDrop.OnCreateNew(drop, cheated && !PlayerProfile.s_bypassCheatChecks);

            Logger.LogDebug(
                $"{FixName}: {station.name} rejected {prefab.name} from peer {sender} because {why}; " +
                (player != null ? "dropped it at their feet." : "dropped it beside the station."));
        }

        // A handler that throws is dropped and the item refunded, so another mod's bug costs no items.
        private static bool ReturnedByAnotherMod(ZNetView station, long sender) {
            if (_handlers == null) { return false; }

            foreach (Func<ZNetView, long, bool> handler in _handlers.GetInvocationList()) {
                try {
                    if (handler(station, sender)) { return true; }
                } catch (Exception ex) {
                    RemoveHandler(handler);
                    Logger.LogError(
                        $"A station refund handler from {handler.Method.DeclaringType?.Assembly.GetName().Name} " +
                        $"threw and has been removed: {ex}");
                }
            }

            return false;
        }

        // The routed RPC sender id is the sender's session id, which is also the owner of its player ZDO.
        private static Player FindPlayer(long peer) {
            foreach (Player player in Player.GetAllPlayers()) {
                ZNetView nview = player.m_nview;
                if (nview != null && nview.IsValid() && nview.GetZDO().GetOwner() == peer) { return player; }
            }

            return null;
        }
    }
}
