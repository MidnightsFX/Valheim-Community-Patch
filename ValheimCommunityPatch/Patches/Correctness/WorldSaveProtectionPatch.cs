using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Splatform;

namespace ValheimCommunityPatch.Patches.Correctness {
    // An error in the clean-up or auto-backup after a world save deletes the finished save; a failed .ok write goes unseen.
    // Checks the new save is stored before the old one goes, contains later errors, and rewrites chunk files that vanished.
    // A locked file, a full disk or a lost cloud file no longer leaves a world that cannot be loaded.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class WorldSaveProtectionPatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(WorldSaveProtectionPatch),
                ValConfig.SectionCorrectness,
                "Protect World Saves",
                true,
                "Keeps the previous world save until the new one is safely stored, and stops an error during " +
                "clean-up or the auto-backup from deleting a finished save.");
        }

        private static readonly MethodInfo FinishMethod = AccessTools.Method(typeof(FileWriter), nameof(FileWriter.Finish));
        private static readonly MethodInfo FinishSaveFileMethod =
            AccessTools.Method(typeof(WorldSaveProtectionPatch), nameof(FinishSaveFile));

        // Above zero while this thread is saving or listing worlds, where a file that cannot be deleted is only clutter.
        [ThreadStatic] private static int _toleratesFailedDeletes;

        // First, so AsyncSave's prefix, which takes the dirty chunks itself, sees the ones this adds.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SaveWorld))]
        private static void SaveWorldPrefix(ZNet __instance) {
            Thread previousSave = __instance.m_saveThread;
            if (!Enabled.Value || (previousSave != null && previousSave.IsAlive)) { return; }

            ForgetLostChunks(__instance.m_zdoMan, ZNet.m_world);
        }

        // A chunk missing from the index is written again from memory by the save about to start.
        private static void ForgetLostChunks(ZDOMan zdoMan, World world) {
            Dictionary<ZoneSystem.ChunkIndex, ChunkSaveMapping.ChunkInfo> chunks = zdoMan?.m_chunkSaveMapping?.Chunks;
            if (chunks == null || chunks.Count == 0 || world == null
                || zdoMan.m_currentSaveState != ZDOMan.SaveState.NotSaving) {
                return;
            }

            bool cloud = world.m_fileSource.IsCloud();
            if (cloud && !(FileHelpers.CloudStorageSupportedAndEnabled && FileHelpers.Mount(SaveDataAccess.Read))) { return; }

            try {
                string directory = world.GetSaveDirectory(world.m_fileSource);
                HashSet<string> stored = StoredFiles(directory, world.m_fileSource);
                foreach (ZoneSystem.ChunkIndex index in chunks.Keys.ToList()) {
                    string file = zdoMan.m_chunkSaveMapping.GetChunkFilename(index);
                    if (stored.Contains(file) || FileHelpers.Exists(directory + file, world.m_fileSource)) { continue; }

                    Logger.LogWarning($"World save file {file} has disappeared from storage; writing it again from memory.");
                    chunks.Remove(index);
                    if (index.Equals(ZoneSystem.ChunkPortal)) { zdoMan.SetDirtyPortals(); }
                }
            } finally {
                if (cloud) { FileHelpers.Unmount(); }
            }
        }

        // One listing in place of a file check per chunk, on the main thread. A failed cloud listing comes back
        // empty, so a file missing from it is still checked on its own.
        private static HashSet<string> StoredFiles(string directory, FileHelpers.FileSource source) {
            try {
                return new HashSet<string>(FileHelpers.GetFiles(source, directory).Select(Path.GetFileName));
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                return new HashSet<string>();
            }
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SaveWorldThread))]
        private static IEnumerable<CodeInstruction> SaveWorldThreadTranspiler(
            IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions, FinishMethod, FinishSaveFileMethod, "ZNet.SaveWorldThread", expected: 2, patched: original);

        // The .ok file is written last, and the previous save is deleted right after it. Throwing here makes the
        // game undo the new save instead, and try again at the next one.
        private static void FinishSaveFile(FileWriter writer) {
            writer.Finish();
            if (!Enabled.Value || !writer.m_path.EndsWith(".ok", StringComparison.Ordinal)) { return; }

            string lost = FindLostFile(writer);
            if (lost == null) { return; }

            // The game's undo leaves this one behind.
            FileHelpers.Delete(writer.m_path, writer.m_fileSource);
            throw new IOException($"{lost} was not stored, so the previous save is kept.");
        }

        private static string FindLostFile(FileWriter okWriter) {
            string okFile = SaveSystem.MainOKFileName();
            if (okWriter.Status != FileWriter.WriterStatus.CloseSucceeded) { return okFile; }

            string directory = okWriter.m_path.Substring(0, okWriter.m_path.Length - okFile.Length);
            List<string> written = new List<string> {
                okFile, SaveSystem.MainFwl2FileName(), SaveSystem.MainDb2FileName(), SaveSystem.MainChunksFileName()
            };

            ChunkSaveMapping before = ZDOMan.instance.m_chunkSaveMapping;
            ChunkSaveMapping after = ZDOMan.instance.m_chunkSaveMappingCurrent;
            foreach (KeyValuePair<ZoneSystem.ChunkIndex, ChunkSaveMapping.ChunkInfo> chunk in after.Chunks) {
                if (chunk.Value.SaveChunk && before.Get(chunk.Key)?.m_version != chunk.Value.m_version) {
                    written.Add(after.GetChunkFilename(chunk.Key));
                }
            }

            return written.Find(file => !FileHelpers.Exists(directory + file, okWriter.m_fileSource));
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SaveWorldThread))]
        private static void SaveWorldThreadPrefix(out bool __state) {
            __state = true;
            _toleratesFailedDeletes++;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SaveWorldThread))]
        private static void SaveWorldThreadFinalizer(bool __state) {
            if (__state) { _toleratesFailedDeletes--; }
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(FileHelpers), nameof(FileHelpers.Delete))]
        private static Exception DeleteFinalizer(Exception __exception, string path) {
            if (_toleratesFailedDeletes <= 0 || !Enabled.Value
                || !(__exception is IOException || __exception is UnauthorizedAccessException)) {
                return __exception;
            }

            Logger.LogWarning($"Could not delete old save file {path}: {__exception.Message}");
            return null;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.ConsiderAutoBackup))]
        private static Exception ConsiderAutoBackupFinalizer(Exception __exception, SaveDataType dataType) {
            if (__exception == null || !Enabled.Value) { return __exception; }

            Logger.LogError($"The {dataType} auto-backup failed; the save itself is fine. {__exception}");
            SaveSystem.InvalidateCache(dataType);
            return null;
        }

        // An error before BeginSave still reaches EndSave, whose Unmount then has no Mount to match and throws the
        // game's count of cloud users off for the rest of the session.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveSystem), nameof(SaveSystem.EndSave))]
        private static void EndSavePrefix(FileHelpers.FileSource fileSource) {
            if (Enabled.Value && !SaveSystem.s_saving && fileSource.IsCloud()) {
                FileHelpers.Mount(SaveDataAccess.ReadWrite);
            }
        }

        // The world list deletes every set of _main files that is not whole. That includes one still being written,
        // and the only one a damaged world has left. Files taken out of the list here are neither listed nor deleted.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveCollection), nameof(SaveCollection.KeepOnlyNewest))]
        private static void KeepOnlyNewestPrefix(ref List<string> allFiles, FileHelpers.FileSource fileSource, out bool __state) {
            __state = true;
            _toleratesFailedDeletes++;
            if (!Enabled.Value) { return; }

            HashSet<string> spared = new HashSet<string>();
            foreach (IGrouping<string, string> world in allFiles.Where(IsMainFile).GroupBy(Path.GetDirectoryName)) {
                string saving = SetBeingSaved(world.Key, fileSource);
                List<IGrouping<string, string>> sets = world.GroupBy(Path.GetFileNameWithoutExtension).ToList();
                bool loadable = sets.Exists(set => set.Key != saving && IsWhole(set));

                foreach (IGrouping<string, string> set in sets) {
                    if (!loadable || set.Key == saving) { spared.UnionWith(set); }
                }

                if (!loadable && saving == null) {
                    Logger.LogWarning($"World save {world.Key} has no complete set of main files; leaving what is there.");
                }
            }

            if (spared.Count > 0) { allFiles = allFiles.Where(file => !spared.Contains(file)).ToList(); }
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(SaveCollection), nameof(SaveCollection.KeepOnlyNewest))]
        private static void KeepOnlyNewestFinalizer(bool __state) {
            if (__state) { _toleratesFailedDeletes--; }
        }

        private static bool IsMainFile(string path) => Path.GetFileName(path).StartsWith("_main.", StringComparison.Ordinal);

        // A world that has never been saved has only its .fwl2.
        private static bool IsWhole(IGrouping<string, string> set) =>
            set.Count() == 4 || (set.Key == "_main.0" && set.Count() == 1 && set.First().EndsWith(".fwl2", StringComparison.Ordinal));

        private static string SetBeingSaved(string directory, FileHelpers.FileSource fileSource) {
            World world = ZNet.m_world;
            return SaveSystem.s_saving && world != null && world.m_fileSource == fileSource
                && Path.GetFileName(directory) == world.m_worldName
                ? "_main." + SaveSystem.s_currentSaveNumber
                : null;
        }
    }
}
