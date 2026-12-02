using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Repeated Snow Updates: WearNTear.UpdateSnowVisual hands each snowy piece's snow level to MaterialMan on every wear visit, which re-applies all its material values to every renderer though the level rarely changes.
    // Transpiles UpdateSnowVisual to skip that MaterialMan.SetValue when the piece's material values already hold the same level.
    // Snowy bases stop re-sending every piece's material values to its renderers each wear sweep, on clients and servers alike.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(WearNTear))]
    internal static class SnowLevelWritePatch {
        private const string Site = "WearNTear.UpdateSnowVisual";

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(SnowLevelWritePatch));

        private static readonly MethodInfo SetValueDefinition = typeof(MaterialMan)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == nameof(MaterialMan.SetValue) && m.IsGenericMethodDefinition
                && m.GetParameters().Length == 4 && m.GetParameters()[0].ParameterType == typeof(GameObject));

        private static readonly MethodInfo SetSnowLevelMethod = AccessTools.DeclaredMethod(typeof(SnowLevelWritePatch), nameof(SetSnowLevel));

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(WearNTear.UpdateSnowVisual))]
        private static IEnumerable<CodeInstruction> UpdateSnowVisualTranspiler(IEnumerable<CodeInstruction> instructions) {
            if (SetValueDefinition == null || SetSnowLevelMethod == null) {
                PatchHelper.WarnOnce($"{Site}: MaterialMan.SetValue was not found, so this fix is inactive.");
                return instructions;
            }

            List<CodeInstruction> codes = PatchHelper.Copy(instructions);

            // The instance method's receiver becomes the static replacement's first argument.
            int replaced = 0;
            foreach (CodeInstruction code in codes) {
                if (!(code.operand is MethodInfo called) || !called.IsGenericMethod
                    || called.GetGenericMethodDefinition() != SetValueDefinition
                    || called.GetGenericArguments()[0] != typeof(float)) {
                    continue;
                }

                code.opcode = OpCodes.Call;
                code.operand = SetSnowLevelMethod;
                replaced++;
            }

            if (replaced != 1) {
                PatchHelper.WarnOnce(
                    $"{Site}: expected 1 snow level write, found {replaced}, so this fix is inactive. Another mod has " +
                    "most likely already rewritten the method - if so, nothing is wrong.");
                return instructions;
            }

            return codes;
        }

        // Unchanged, the write only re-queues the container, whose UpdateBlock then sets the same block on
        // the same renderers again. Property blocks stay on a renderer until replaced, and nothing else
        // replaces a building piece's.
        private static void SetSnowLevel(MaterialMan man, GameObject go, int nameID, float value, bool updateRenderers) {
            if (!updateRenderers && !ApiSwitch.Off
                && man.m_blocks.TryGetValue(go.GetInstanceID(), out MaterialMan.PropertyContainer container)
                && container.m_shaderProperties.TryGetValue(nameID, out MaterialMan.ShaderPropertyBase held)
                && held is MaterialMan.ShaderProperty<float> level && level.Get() == value) {
                return;
            }

            man.SetValue(go, nameID, value, updateRenderers);
        }
    }
}
