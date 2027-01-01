using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Splatform;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Undoing a failed cloud rename repeats the move instead of reversing it, and failed cloud copies count as done.
    // Renames by copying everything before deleting anything, and checks every copied file, removing a partial copy.
    // A backup restore or auto-backup either completes or reports a failure, and never costs the current world.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(SaveSystem))]
    internal static class BackupRestorePatch {
        internal static FixToggle Enabled;

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(BackupRestorePatch),
                ValConfig.SectionCorrectness,
                "Safe Backup Restores",
                true,
                "Stops a failed cloud write while restoring a world backup from damaging the current world, and " +
                "reports an incomplete backup copy instead of keeping it.");
        }

        internal struct CopyState {
            internal bool Checking;
            internal string Destination;
            internal Dictionary<string, ulong> Sizes;
            internal Dictionary<string, ulong> AlreadyThere;
        }

        // Local worlds are renamed as a whole directory, which cannot half fail.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(SaveSystem.Rename))]
        private static bool RenamePrefix(SaveFile file, string newName, ref bool __result, bool __runOriginal) {
            if (!__runOriginal || !Enabled.Value || !file.IsChunked || !file.m_source.IsCloud()) { return true; }

            __result = RenameInCloud(file, newName);
            if (!__result) { SaveSystem.InvalidateCache(); }

            return false;
        }

        private static bool RenameInCloud(SaveFile file, string newName) {
            string directory = Path.GetDirectoryName(file.ChunkedDirectory).EnsureSlashesAndEndingSlash() + newName + "/";
            string[] sources = file.AllPaths;
            string[] targets = Array.ConvertAll(sources, source => directory + Path.GetFileName(source));

            if (!FileHelpers.Mount(SaveDataAccess.ReadWrite)) { return false; }

            try {
                for (int i = 0; i < sources.Length; i++) {
                    if (FileHelpers.CloudStorage.CopyFile(sources[i], targets[i], CloudStorageFileGrouping.SameFolder)) { continue; }

                    Logger.LogError($"Could not copy {sources[i]} to {targets[i]}; the world stays as it was.");
                    for (int copied = 0; copied <= i; copied++) { FileHelpers.Delete(targets[copied], file.m_source); }
                    return false;
                }

                // A whole old set left next to a restored one could win over it, so that is a failure too. The
                // copy stays, since by now it may be the only complete one.
                foreach (string source in sources) { FileHelpers.Delete(source, file.m_source); }
                string left = Array.Find(sources, source => FileHelpers.Exists(source, file.m_source));
                if (left != null) {
                    Logger.LogError($"Could not delete {left}; the world was copied to {directory}.");
                    return false;
                }
            } finally {
                FileHelpers.Unmount();
            }

            SaveWithBackups save = file.ParentSaveWithBackups;
            save.RemoveSaveFile(file);
            save.AddSaveFile(targets, file.m_source);
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(nameof(SaveSystem.CopyDirectory))]
        private static bool CopyDirectoryPrefix(
            SaveFile file, string newName, FileHelpers.FileSource destinationLocation, ref bool __result, out CopyState __state) {
            __state = default;
            if (!Enabled.Value) { return true; }

            try {
                __state.Destination = newName.EnsureSlashesAndEndingSlash();
                __state.AlreadyThere = SizesIn(__state.Destination, destinationLocation);
                __state.Sizes = SizesIn(file.ChunkedDirectory.EnsureSlashesAndEndingSlash(), file.m_source);
            } catch (Exception ex) {
                // Nothing has been copied yet, and no caller handles an exception.
                Logger.LogError($"Could not read the files of a world save to copy to {newName}: {ex}");
                SaveSystem.InvalidateCache();
                __result = false;
                return false;
            }

            __state.Checking = true;
            return true;
        }

        // Swallows the error of a failed copy: every caller handles false, and none handles an exception.
        [HarmonyFinalizer]
        [HarmonyPatch(nameof(SaveSystem.CopyDirectory))]
        private static Exception CopyDirectoryFinalizer(
            Exception __exception, FileHelpers.FileSource destinationLocation, ref bool __result, CopyState __state) {
            if (!__state.Checking) { return __exception; }

            string problem = __exception?.ToString();
            if (problem == null) {
                string missing = __state.Sizes.Keys.FirstOrDefault(name => !IsStored(__state, name, destinationLocation));
                if (missing == null && __result) { return null; }

                problem = missing == null ? "the game reported a failure" : $"{missing} was not stored";
            }

            Logger.LogError($"Could not copy a world save to {__state.Destination}: {problem}");
            RemovePartialCopy(__state, destinationLocation);
            SaveSystem.InvalidateCache();
            __result = false;
            return null;
        }

        private static bool IsStored(CopyState copy, string name, FileHelpers.FileSource destination) {
            string path = copy.Destination + name;
            return FileHelpers.Exists(path, destination) && FileHelpers.GetFileSize(path, destination) == copy.Sizes[name];
        }

        // A file that was there before is left alone unless the copy changed it: half written, it is no use to anyone.
        private static void RemovePartialCopy(CopyState copy, FileHelpers.FileSource destination) {
            try {
                foreach (string name in copy.Sizes.Keys) {
                    string path = copy.Destination + name;
                    if (!FileHelpers.Exists(path, destination)) { continue; }

                    if (!copy.AlreadyThere.TryGetValue(name, out ulong before)
                        || FileHelpers.GetFileSize(path, destination) != before) {
                        FileHelpers.Delete(path, destination);
                    }
                }

                if (destination.IsNotCloud() && Directory.Exists(copy.Destination)
                    && !Directory.EnumerateFileSystemEntries(copy.Destination).Any()) {
                    Directory.Delete(copy.Destination);
                }
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Logger.LogWarning($"Could not remove the partial copy {copy.Destination}: {ex.Message}");
            }
        }

        private static Dictionary<string, ulong> SizesIn(string directory, FileHelpers.FileSource source) {
            Dictionary<string, ulong> sizes = new Dictionary<string, ulong>();
            if (source.IsNotCloud() && !Directory.Exists(directory)) { return sizes; }

            foreach (string path in FileHelpers.GetFiles(source, directory)) {
                if (SaveSystem.s_saveFileExtensions.Contains(Path.GetExtension(path))) {
                    sizes[Path.GetFileName(path)] = FileHelpers.GetFileSize(path, source);
                }
            }

            return sizes;
        }
    }
}
