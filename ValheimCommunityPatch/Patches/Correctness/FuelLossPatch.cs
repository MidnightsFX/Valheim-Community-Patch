using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Vanilla removes fuel or ore before the owner credits it by RPC, so an item sent to an absent owner is destroyed.
    // Prefixes Smelter.OnAddFuel, Smelter.OnAddOre, Fireplace.Interact and Fireplace.UseItem to claim such a station first.
    // Fuel and ore fed to a smelter, kiln or fireplace that nobody is running are no longer lost.
    // Provenance: same root cause as Zen.ModLib's FixFuelLeak.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class FuelLossPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(FuelLossPatch),
                ValConfig.SectionCorrectness,
                "Fix Fuel And Ore Loss",
                true,
                "Takes over a smelter, kiln or fireplace before adding fuel or ore when it has no owner or its " +
                "owner has left the game, so the item is not lost.");
        }

        // Never claimed from an owner still in the game: it runs the station until it hears of the claim, and its
        // next update has the higher data revision, which replaces the whole ZDO and the item just added with it.
        private static void ClaimIfAbandoned(ZNetView nview) {
            if (Enabled == null || !Enabled.Value) { return; }
            if (nview == null || !nview.IsValid() || nview.IsOwner()) { return; }
            if (MayBeInGame(nview.GetZDO().GetOwner())) { return; }

            nview.ClaimOwnership();
        }

        private static bool MayBeInGame(long owner) {
            if (owner == 0L) { return false; }

            ZNet znet = ZNet.instance;
            if (znet.GetPeer(owner) != null) { return true; }
            if (znet.IsServer()) { return false; }

            // A client has only the server as a peer, and knows the others by their characters. A respawning
            // player is listed without one, so could be the owner.
            foreach (ZNet.PlayerInfo info in znet.GetPlayerList()) {
                if (info.m_characterID.IsNone() || info.m_characterID.UserID == owner) { return true; }
            }

            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Smelter), "OnAddFuel")]
        private static void SmelterOnAddFuelPrefix(Smelter __instance) => ClaimIfAbandoned(__instance.m_nview);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Smelter), "OnAddOre")]
        private static void SmelterOnAddOrePrefix(Smelter __instance) => ClaimIfAbandoned(__instance.m_nview);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.Interact))]
        private static void FireplaceInteractPrefix(Fireplace __instance) => ClaimIfAbandoned(__instance.m_nview);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.UseItem))]
        private static void FireplaceUseItemPrefix(Fireplace __instance) => ClaimIfAbandoned(__instance.m_nview);
    }
}
