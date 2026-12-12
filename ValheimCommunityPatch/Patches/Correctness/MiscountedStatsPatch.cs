using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Pickables and cooking stations hold stats saved before the stat list grew, so thistle counts as a death by birch.
    // Transpiles their stat calls and the guardian power name checks.
    // Picking, cooking and guardian powers raise the stat they are meant to. What is already counted stays.
    // Provenance: cause and pickable fix found by sh0xy (issue #37).
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class MiscountedStatsPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(MiscountedStatsPatch),
                ValConfig.SectionCorrectness,
                "Fix Miscounted Stats",
                true,
                "Stops thistle and other pickups, and the Frost Foundry, counting as deaths by birch tree, and counts " +
                "seeds, Ashlands vines and boss powers under their own stats.");
        }

        private static readonly MethodInfo IncrementMethod = AccessTools.Method(typeof(Game), nameof(Game.IncrementPlayerStat));
        private static readonly MethodInfo GetNameMethod = AccessTools.PropertyGetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
        private static readonly MethodInfo GetPrefabNameMethod = AccessTools.Method(typeof(Utils), nameof(Utils.GetPrefabName), new[] { typeof(string) });

        // Checked where the stat is raised rather than on the prefabs: cave and Morkhalla rooms hold their own copies.
        private static void CountPicked(Game game, PlayerStatType stat, float amount, bool cheated) {
            if (Enabled.Value) { stat = HarvestStat(stat); }
            if (stat != PlayerStatType.None) { game.IncrementPlayerStat(stat, amount, cheated); }
        }

        private static void CountCooked(Game game, PlayerStatType stat, float amount, bool cheated) {
            // The oven's stats are None, which the game raises as a stat of its own.
            if (Enabled.Value && (stat < PlayerStatType.CraftFood || stat > PlayerStatType.CraftGrillBonus)) { return; }

            game.IncrementPlayerStat(stat, amount, cheated);
        }

        // Thirteen Craft stats went in ahead of the Harvest ones, so a value saved before that reads as a Craft stat:
        // the vegetable seeds hold what was HarvestCrop, the Ashlands vine what was HarvestVine.
        private static PlayerStatType HarvestStat(PlayerStatType stat) {
            switch (stat) {
                case PlayerStatType.CraftFoodBonus: return PlayerStatType.HarvestCrop;
                case PlayerStatType.CraftGrillBonus: return PlayerStatType.HarvestVine;
            }

            return stat >= PlayerStatType.HarvestCrop && stat <= PlayerStatType.HarvestBonus ? stat : PlayerStatType.None;
        }

        // The game looks for GP_Ashlands, but Fader's power is named GP_Fader.
        private static string PowerStatName(string power) =>
            Enabled.Value && power == "GP_Fader" ? "GP_Ashlands" : power;

        // Every boss stone's stand is called "itemstand", so the game's check of the stand's name never matches.
        private static string StandPowerName(ItemStand stand) =>
            Enabled.Value ? PowerStatName(stand.m_guardianPower.name) : stand.name;

        private static string UsedPowerName(string name) => PowerStatName(Utils.GetPrefabName(name));

        // Priority.Last on all four: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Pickable), nameof(Pickable.Interact))]
        private static IEnumerable<CodeInstruction> PickTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions, IncrementMethod, AccessTools.Method(typeof(MiscountedStatsPatch), nameof(CountPicked)),
                "Pickable.Interact", expected: 1, patched: original);

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(CookingStation), nameof(CookingStation.OnInteract))]
        private static IEnumerable<CodeInstruction> CookTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions, IncrementMethod, AccessTools.Method(typeof(MiscountedStatsPatch), nameof(CountCooked)),
                "CookingStation.OnInteract", expected: 2, patched: original);

        // Ldarg_0 straight before get_name is the stand's own name; the power's name comes off m_guardianPower.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(ItemStand), nameof(ItemStand.DelayedPowerActivation))]
        private static IEnumerable<CodeInstruction> SetPowerTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceAllMatches(
                instructions,
                new[] { new CodeMatch(OpCodes.Ldarg_0), new CodeMatch(i => i.Calls(GetNameMethod)) },
                new[] { new CodeInstruction(OpCodes.Ldarg_0), CodeInstruction.Call(typeof(MiscountedStatsPatch), nameof(StandPowerName)) },
                "ItemStand.DelayedPowerActivation", expected: 2, patched: original);

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Player), nameof(Player.StartGuardianPower))]
        private static IEnumerable<CodeInstruction> UsePowerTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions, GetPrefabNameMethod, AccessTools.Method(typeof(MiscountedStatsPatch), nameof(UsedPowerName)),
                "Player.StartGuardianPower", expected: 1, patched: original);
    }
}
