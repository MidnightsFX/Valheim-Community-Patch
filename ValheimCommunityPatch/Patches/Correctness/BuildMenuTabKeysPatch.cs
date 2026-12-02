using HarmonyLib;
using UnityEngine.EventSystems;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Closing the hammer menu while its search field has focus leaves Q and E unable to switch tabs until the field is clicked again.
    // Postfixes BuildUi.OnDisable to turn the tab keys back on and drop the hidden field's selection, as its lost deselect would have.
    // Q and E switch tabs every time the menu reopens.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(BuildUi), "OnDisable")]
    internal static class BuildMenuTabKeysPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(BuildMenuTabKeysPatch),
                ValConfig.SectionCorrectness,
                "Fix Build Menu Tab Keys",
                true,
                "Q and E switch the hammer menu's tabs again after the menu was closed while its search bar " +
                "had focus.");
        }

        // Only the search field's deselect handler turns the keys back on. OnDisable removes that handler, and
        // OpenBuildMenu selects a piece before it shows the menu again, so the deselect goes to an inactive
        // field and EventSystem drops it. The selection is cleared too because a reopen with no piece or tag to
        // select keeps it on the field, and F would then focus the field without the select that turns the
        // keys off, so typing Q or E would also switch tabs.
        [HarmonyPostfix]
        private static void Postfix(BuildUi __instance) {
            if (Enabled == null || !Enabled.Value) { return; }

            TabHandler tabs = __instance.m_tabHandler;
            if (tabs == null || tabs.m_keybaordInput) { return; }

            tabs.m_keybaordInput = true;

            EventSystem events = EventSystem.current;
            if (events != null && !events.alreadySelecting && __instance.m_searchField != null
                && events.currentSelectedGameObject == __instance.m_searchField.gameObject) {
                events.SetSelectedGameObject(null);
            }
        }
    }
}
