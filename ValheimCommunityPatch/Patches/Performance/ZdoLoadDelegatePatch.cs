using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix World Load Allocations: ZDO.Load builds 14 delegates for every saved object with data, tens of millions on a large world.
    // Transpiles ZDO.Load to replace each ZDODataHelper.ReadFromDisk call, and the two delegates built for it, with a typed reader.
    // Worlds load with far less garbage, so the server or host spends less of the load collecting it.
    [PatchSide(Side.Server)]
    [HarmonyPatch(typeof(ZDO))]
    internal static class ZdoLoadDelegatePatch {
        private const string Site = "ZDO.Load";
        private const int ExpectedReads = 7;

        private static readonly MethodInfo ReadFromDiskDefinition =
            typeof(ZDODataHelper).GetMethod(nameof(ZDODataHelper.ReadFromDisk), BindingFlags.Public | BindingFlags.Static);

        private static readonly Dictionary<Type, MethodInfo> Readers = new Dictionary<Type, MethodInfo> {
            { typeof(float), Reader(nameof(ReadFloats)) },
            { typeof(UnityEngine.Vector3), Reader(nameof(ReadVec3s)) },
            { typeof(UnityEngine.Quaternion), Reader(nameof(ReadQuaternions)) },
            { typeof(int), Reader(nameof(ReadInts)) },
            { typeof(long), Reader(nameof(ReadLongs)) },
            { typeof(string), Reader(nameof(ReadStrings)) },
            { typeof(byte[]), Reader(nameof(ReadByteArrays)) },
        };

        private static MethodInfo Reader(string name) => AccessTools.DeclaredMethod(typeof(ZdoLoadDelegatePatch), name);

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(ZDO.Load))]
        private static IEnumerable<CodeInstruction> LoadTranspiler(IEnumerable<CodeInstruction> instructions) {
            if (ReadFromDiskDefinition == null) {
                PatchHelper.WarnOnce($"{Site}: ZDODataHelper.ReadFromDisk was not found, so this fix is inactive.");
                return instructions;
            }

            List<CodeInstruction> codes = PatchHelper.Copy(instructions);

            int replaced = 0;
            for (int i = 0; i < codes.Count; i++) {
                if (!(codes[i].operand is MethodInfo called) || !called.IsGenericMethod
                    || called.GetGenericMethodDefinition() != ReadFromDiskDefinition) {
                    continue;
                }
                if (!Readers.TryGetValue(called.GetGenericArguments()[0], out MethodInfo reader) || reader == null) { continue; }

                // The two delegate arguments come right before the call: the package's ReadX bound to the
                // package, then the static ZDOExtraData.Add. Taking them out leaves the reader's own five.
                int start = i - 6;
                if (start < 0 || !BuildsDelegates(codes, start)) { continue; }

                codes.RemoveRange(start, 6);
                i = start;
                codes[i].opcode = OpCodes.Call;
                codes[i].operand = reader;
                replaced++;
            }

            if (replaced != ExpectedReads) {
                PatchHelper.WarnOnce(
                    $"{Site}: expected {ExpectedReads} data reads with their delegates, found {replaced}, so this fix is " +
                    "inactive. Another mod has most likely already rewritten the method - if so, nothing is wrong.");
                return instructions;
            }

            return codes;
        }

        // Nothing may jump into the run, or removing it would strand the jump.
        private static bool BuildsDelegates(List<CodeInstruction> codes, int start) {
            for (int k = start; k < start + 6; k++) {
                if (codes[k].labels.Count > 0 || codes[k].blocks.Count > 0) { return false; }
            }

            return codes[start].IsLdarg(1)
                && codes[start + 1].opcode == OpCodes.Ldftn
                && codes[start + 2].opcode == OpCodes.Newobj
                && codes[start + 3].opcode == OpCodes.Ldnull
                && codes[start + 4].opcode == OpCodes.Ldftn
                && codes[start + 5].opcode == OpCodes.Newobj;
        }

        // ZDODataHelper.ReadFromDisk with direct calls, reading each key before its value as it does.
        private static int Begin(ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            int count = ZDO.ReadNumItems(pkg, version);
            ZDOExtraData.Reserve(uid, type, count);
            return count;
        }

        private static void ReadFloats(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadSingle()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadVec3s(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadVector3()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadQuaternions(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadQuaternion()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadInts(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadInt()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadLongs(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadLong()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadStrings(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadString()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }

        private static void ReadByteArrays(bool read, ZPackage pkg, Version.World version, ZDOExtraData.Type type, ZDOID uid) {
            if (!read) { return; }
            int count = Begin(pkg, version, type, uid);
            for (int i = 0; i < count; i++) { int key = pkg.ReadInt(); ZDOExtraData.Add(uid, key, pkg.ReadByteArray()); }
            ZDOExtraData.RemoveIfEmpty(uid, type);
        }
    }
}
