using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Jotunn.Utils;

namespace ValheimCommunityPatch
{
    [BepInPlugin(PluginGUID, PluginName, PluginVersion)]
    [BepInDependency(Jotunn.Main.ModGuid)]
    // All dependencies here are required to support automatically disabling fixes that would conflict.
    [BepInDependency(Patches.Performance.CreatureSyncDeadbandPatch.NpsGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Patches.Correctness.StationRefundPatch.AutomaticFuelGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(HearthBelowCompat.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Patches.Correctness.RareDropPityPatch.SaveYourLuckGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Patches.Performance.ServerMapCachePatch.ExpandWorldSizeGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(Patches.Correctness.KallAspectPhasePatch.StarLevelSystemGuid, BepInDependency.DependencyFlags.SoftDependency)]
    [NetworkCompatibility(CompatibilityLevel.VersionCheckOnly, VersionStrictness.Minor)]
    [SynchronizationMode(AdminOnlyStrictness.IfOnServer)]
    internal class ValheimCommunityPatch : BaseUnityPlugin
    {
        public const string PluginGUID = "MidnightsFX.ValheimCommunityPatch";
        public const string PluginName = "ValheimCommunityPatch";
        public const string PluginVersion = "0.55.0";

        internal static ManualLogSource Log;

        /// <summary>Unity's main thread, for API calls that must come from it.</summary>
        internal static int MainThreadId;

        private readonly Harmony harmony = new Harmony(PluginGUID);

        private static bool _quitting;

        public void Awake() {
            Log = Logger;
            MainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
            UnityEngine.Application.quitting += OnQuitting;
            ValConfig.Bind(Config);

            // An engine flag with no Harmony patch behind it.
            Patches.Performance.CollisionCallbackReusePatch.Apply();
            FixRegistry.RecordPatched(typeof(Patches.Performance.CollisionCallbackReusePatch), patchedAnything: true);
            ApplyPatches();
        }

        // Each patch class is applied on its own rather than through Harmony.PatchAll, so one that a
        // game update broke takes only its own fix down with it.
        //
        // Three rules every patch class follows:
        //
        //  - Transpilers run at Priority.Last. Harmony applies transpilers in priority order, so
        //    this ensures others changes take priority and the VCP feature is disabled.
        //
        //  - A prefix that replaces a method other mods steer through its arguments runs at
        //    Priority.Last and honors __runOriginal, let others control the method instead if they do
        //
        //  - Client-only fixes (see PatchSide) are not applied on a dedicated server. Server fixes
        //    are applied on a client, due to integrated servers
        private void ApplyPatches() {
            bool patchEverySide = ValConfig.PatchEverySide != null && ValConfig.PatchEverySide.Value;
            bool skipClient = RunMode.IsHeadless && !patchEverySide;
            SortedSet<string> failed = new SortedSet<string>(StringComparer.Ordinal);

            foreach (Type type in LoadableTypes()) {
                try {
                    // Reading the attributes resolves the types they name, which throws for a type
                    // a game update removed, so it belongs inside the try.
                    if (type.GetCustomAttributes(typeof(HarmonyPatch), true).Length == 0) { continue; }

                    if (FixRegistry.HasFailed(type)) { continue; }

                    // Its settings did not bind (logged then), so its hooks would read empty entries.
                    if (ValConfig.FailedToBind(type)) {
                        failed.Add((FixRegistry.FixOf(type) ?? type).Name);
                        FixRegistry.RecordFailed(type);
                        continue;
                    }

                    Side side = PatchSideAttribute.Of(type);

                    if (side == Side.Client && skipClient) {
                        FixRegistry.RecordSkipped(type);
                        Log.LogDebug($"Skipped {type.Name}: client-only, and this process is headless.");
                        continue;
                    }

                    // Empty when the class's Prepare declined, which is how fixes stand down at
                    // startup for a mod they know (HearthBelow, NPS, SLS).
                    List<MethodInfo> patched = harmony.CreateClassProcessor(type).Patch();
                    FixRegistry.RecordPatched(type, patched != null && patched.Count > 0);
                    Log.LogDebug($"Applied {type.Name} {PatchSideAttribute.Tag(side)}.");
                } catch (Exception ex) {
                    Log.LogError($"Could not apply {type.Name}: {ex}");
                    failed.Add((FixRegistry.FixOf(type) ?? type).Name);
                    FixRegistry.RecordFailed(type);
                    PatchHelper.RemoveHooks(harmony, type);
                }
            }

            HookAudit.Snapshot(harmony);

            List<Side> applied = FixRegistry.FixesWith(FixRegistry.Outcome.Applied).ConvertAll(PatchSideAttribute.Of);
            Log.LogInfo(
                $"{applied.Count} fix(es) applied: {applied.Count(side => side == Side.Server)} server, " +
                $"{applied.Count(side => side == Side.Both)} both, {applied.Count(side => side == Side.Client)} client.");

            int skipped = skipClient
                ? FixRegistry.FixesWith(FixRegistry.Outcome.NotApplied).Count(fix => PatchSideAttribute.Of(fix) == Side.Client)
                : 0;
            if (skipped > 0) {
                Log.LogInfo(
                    $"{skipped} client-only fix(es) not applied: this process has no graphics device, " +
                    "so it is a dedicated server and nothing would ever reach them. If that is wrong, " +
                    "set 'Patch Every Side' in the config.");
            }

            if (failed.Count > 0) {
                Log.LogWarning(
                    $"{failed.Count} fix(es) failed and are off: {string.Join(", ", failed)}. The failures above are " +
                    "usually caused by a Valheim update changing a patched method; the remaining fixes are unaffected.");
            }
        }

        // GetTypes throws when any one type cannot load, for one whose base type a game update
        // removed, say; the rest are still in the exception.
        private static IEnumerable<Type> LoadableTypes() {
            try {
                return Assembly.GetExecutingAssembly().GetTypes();
            } catch (ReflectionTypeLoadException ex) {
                foreach (Exception loader in ex.LoaderExceptions) {
                    if (loader != null) { Log.LogError($"A patch class could not be loaded: {loader.Message}"); }
                }

                return ex.Types.Where(type => type != null);
            }
        }

        private static void OnQuitting() => _quitting = true;

        public void OnDestroy() {
            // Nothing to restore or unpatch for a process that is exiting.
            if (_quitting) { return; }

            UnityEngine.Application.quitting -= OnQuitting;

            // Before the hooks that would otherwise hand things back to the game go away.
            FixRegistry.TurnOffAll();
            Patches.Performance.ModelTemplatePatch.DropAll();
            harmony.UnpatchSelf();
        }
    }
}
