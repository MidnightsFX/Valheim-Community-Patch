using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Unity.Collections;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Tar Pit Buffer Disposal: a tar pit whose Awake failed throws from OnDestroy, leaking its mesh and buffers.
    // Transpiles LiquidVolume.OnDestroy to join only a started builder thread and dispose only created arrays.
    // A tar pit that failed to load unloads cleanly instead of throwing during scene teardown.
    // Provenance: Azumatt's MyPitsDontLeak (MIT), which replaces both methods wholesale.
    [PatchSide(Side.Client)]
    [HarmonyPatch(typeof(LiquidVolume))]
    internal static class LiquidVolumeLeakPatch {
        private static readonly MethodInfo SafeDisposeMethod =
            AccessTools.Method(typeof(LiquidVolumeLeakPatch), nameof(SafeDispose));

        private static readonly MethodInfo JoinMethod = AccessTools.Method(typeof(Thread), nameof(Thread.Join), Type.EmptyTypes);
        private static readonly MethodInfo SafeJoinMethod = AccessTools.Method(typeof(LiquidVolumeLeakPatch), nameof(SafeJoin));

        // Awake allocates the arrays and starts the thread in its last lines, so one that threw earlier has neither.
        private static void SafeJoin(Thread builder) => builder?.Join();

        private static void SafeDispose<T>(ref NativeArray<T> array) where T : struct {
            if (array.IsCreated) { array.Dispose(); }
        }

        private static bool IsNativeArrayOf(Type type) =>
            type != null && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(NativeArray<>);

        // The managed pointer to the field is already on the stack from the ldflda, so the
        // signatures line up. Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch("OnDestroy")]
        private static IEnumerable<CodeInstruction> OnDestroyTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> codes = PatchHelper.Copy(instructions);

            int joins = 0;
            int disposals = 0;
            for (int i = 0; i < codes.Count; i++) {
                if (codes[i].opcode != OpCodes.Call && codes[i].opcode != OpCodes.Callvirt) { continue; }
                if (!(codes[i].operand is MethodInfo method)) { continue; }

                if (method == JoinMethod) {
                    codes[i].opcode = OpCodes.Call;
                    codes[i].operand = SafeJoinMethod;
                    joins++;
                    continue;
                }

                if (method.Name != nameof(NativeArray<int>.Dispose) || !IsNativeArrayOf(method.DeclaringType)) { continue; }

                Type elementType = method.DeclaringType.GetGenericArguments()[0];
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = SafeDisposeMethod.MakeGenericMethod(elementType);
                disposals++;
            }

            if (joins == 0 || disposals == 0) {
                PatchHelper.LogStandDown(
                    "LiquidVolume.OnDestroy",
                    $"found {joins} thread join(s) and {disposals} array disposal(s) to guard",
                    original, fix: typeof(LiquidVolumeLeakPatch));
                return instructions;
            }

            return codes;
        }
    }
}
