using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // The game counts the west edge of the world as ExploreEast and the east edge as ExploreWest, and the NoMap pair too.
    // Transpiles Player.UpdateStats to swap them as they are raised.
    // Stats and achievements name the edge the player reached. What is already counted stays.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class ExploreDirectionPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(ExploreDirectionPatch),
                ValConfig.SectionCorrectness,
                "Fix East West Exploration",
                true,
                "Counts the east and west edges of the world under the right names, which the game has swapped, in your " +
                "stats and the exploration achievements.");
        }

        private static readonly FieldInfo XField = AccessTools.Field(typeof(Vector3), nameof(Vector3.x));
        private static readonly MethodInfo DirectionMethod = AccessTools.Method(typeof(ExploreDirectionPatch), nameof(Direction));

        private static PlayerStatType Direction(PlayerStatType stat) {
            if (!Enabled.Value) { return stat; }

            switch (stat) {
                case PlayerStatType.ExploreEast: return PlayerStatType.ExploreWest;
                case PlayerStatType.ExploreWest: return PlayerStatType.ExploreEast;
                case PlayerStatType.ExploreEastNoMap: return PlayerStatType.ExploreWestNoMap;
                case PlayerStatType.ExploreWestNoMap: return PlayerStatType.ExploreEastNoMap;
                default: return stat;
            }
        }

        // Only the swapped order is touched: East raised behind a check for a low x, West behind one for a high x.
        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Player), nameof(Player.UpdateStats), new Type[0])]
        private static IEnumerable<CodeInstruction> UpdateStatsTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> codes = PatchHelper.Copy(instructions);

            int side = 0;
            int found = 0;
            for (int i = 1; i < codes.Count; i++) {
                if (codes[i].opcode == OpCodes.Ldc_R4) {
                    side = codes[i - 1].LoadsField(XField) ? Math.Sign((float)codes[i].operand) : 0;
                    continue;
                }

                bool swapped =
                    (side < 0 && (codes[i].LoadsConstant(PlayerStatType.ExploreEast) || codes[i].LoadsConstant(PlayerStatType.ExploreEastNoMap))) ||
                    (side > 0 && (codes[i].LoadsConstant(PlayerStatType.ExploreWest) || codes[i].LoadsConstant(PlayerStatType.ExploreWestNoMap)));
                if (!swapped) { continue; }

                codes.Insert(++i, new CodeInstruction(OpCodes.Call, DirectionMethod));
                found++;
            }

            if (found == 4) { return codes; }

            PatchHelper.LogStandDown("Player.UpdateStats", $"expected 4 east and west stats the wrong way round, found {found}", original, fix: typeof(ExploreDirectionPatch));
            return instructions;
        }
    }
}
