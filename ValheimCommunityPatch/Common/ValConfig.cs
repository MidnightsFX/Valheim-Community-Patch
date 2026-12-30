using BepInEx.Configuration;
using System;
using System.Collections.Generic;

#pragma warning disable IDE0130
namespace ValheimCommunityPatch {
#pragma warning restore IDE0130

    /// <summary>Binds every config entry and holds the shared bind helpers.</summary>
    internal static class ValConfig {
        public static ConfigFile cfg;

        public static ConfigEntry<bool> EnableDebugMode;
        public static ConfigEntry<bool> PatchEverySide;

        // Correctness and terrain fixes each have an on/off toggle. Performance fixes are always
        // on; the Performance section holds only their tuning values. The exceptions can be turned
        // off: Fix Idle Creature Sync, which changes what other players see, by a bounded amount,
        // Fix Creature Crowd Slowdown, which changes how a packed crowd of creatures moves,
        // Fix Portal Destination Send Delay, which sends players areas they may not visit, Fix
        // Hourly Server Freeze, which moves when the game's asset cleanup runs, Fix Snow Paint Saves,
        // which delays saving snow on the ground, and, per player, Fix Building Renderer Overhead.
        public const string SectionPerformance = "Fixes - Performance";
        public const string SectionCorrectness = "Fixes - Correctness";
        public const string SectionTerrain = "Fixes - Terrain";

        // Opt-in, off by default: each trades a little re-allocation or a shorter safety margin
        // for memory a long-running server never otherwise gets back, the operator's call to make.
        public const string SectionServerMemory = "Fixes - Server Memory";

        // Verify toggles and other diagnostics. Kept apart from the fixes so nobody mistakes them
        // for one: each deliberately costs the work its fix exists to avoid.
        public const string SectionDebug = "Debug";

        /// <summary>Binds every entry, then writes the file once.</summary>
        internal static void Bind(ConfigFile file) {
            cfg = file;

            // One file write at the end instead of BepInEx's default of one per entry.
            cfg.SaveOnConfigSet = false;

            EnableDebugMode = cfg.Bind("Client config", "EnableDebugMode", false,
                new ConfigDescription("Enables Debug logging.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));
            Logger.SetDebug(EnableDebugMode.Value);
            EnableDebugMode.SettingChanged += (sender, args) => Logger.SetDebug(EnableDebugMode.Value);

            // A plain client-side entry, not server-synced: it is read while patches are applied,
            // long before anything could be synced down, and it describes this machine.
            PatchEverySide = cfg.Bind("Client config", "Patch Every Side", false,
                new ConfigDescription(
                    "Applies every fix regardless of which side it is for. Normally the client-only " +
                    "fixes are not applied on a dedicated server, because nothing there could ever " +
                    "reach them. Turn this on only if this machine has a display but was detected as " +
                    "headless. Requires a game restart.",
                    null,
                    new ConfigurationManagerAttributes { IsAdvanced = true }));

            BindFixConfig();

            cfg.SaveOnConfigSet = true;
            cfg.Save();
        }

        // Each fix binds its own entries here: correctness and terrain fixes their toggle,
        // performance fixes their tuning and Verify entries. Fixes with nothing to configure
        // bind nothing.
        private static readonly Action[] FixBinders = {
            TeardownHooks.BindConfig,
            Patches.Performance.OrphanZdoIndexPatch.BindConfig,
            Patches.Performance.ZdoPrefabIndexPatch.BindConfig,
            Patches.Performance.HeightmapLookupPatch.BindConfig,
            Patches.Performance.StaticPhysicsCachePatch.BindConfig,
            Patches.Performance.ClutterRebuildCapPatch.BindConfig,
            Patches.Performance.GrassBuildThreadPatch.BindConfig,
            Patches.Performance.HeightmapBuilderThroughputPatch.BindConfig,
            Patches.Performance.ZoneGenPacingPatch.BindConfig,
            Patches.Performance.LoadingZoneCadencePatch.BindConfig,
            Patches.Performance.LocationSpawnPacingPatch.BindConfig,
            Patches.Performance.DungeonRoomSpreadPatch.BindConfig,
            Patches.Performance.GhostDungeonStandInPatch.BindConfig,
            Patches.Performance.LocationRoomPreloadPatch.BindConfig,
            Patches.Performance.ModelTemplatePatch.BindConfig,
            Patches.Performance.MinimapFogUploadPatch.BindConfig,
            Patches.Performance.TerrainLodSpreadPatch.BindConfig,
            Patches.Performance.WearSupportLookupPatch.BindConfig,
            Patches.Performance.SceneIdleSkipPatch.BindConfig,
            Patches.Performance.LightCostPatch.BindConfig,
            Patches.Performance.PieceRenderBatchPatch.BindConfig,
            Patches.Performance.RemoveSweepPacingPatch.BindConfig,
            Patches.Performance.SpawnQueueCachePatch.BindConfig,
            Patches.Performance.SectorInstanceIndexPatch.BindConfig,
            Patches.Performance.SupportSleepPatch.BindConfig,
            Patches.Performance.ZoneDiffRemovalPatch.BindConfig,
            Patches.Performance.DeadZdoEvictPatch.BindConfig,
            Patches.Performance.ZdoDataPoolTrimPatch.BindConfig,
            Patches.Performance.ZdoMemoryStats.BindConfig,
            Patches.Performance.WorldGenTimingStats.BindConfig,
            Patches.Performance.CreatureSyncDeadbandPatch.BindConfig,
            Patches.Performance.CreatureCrowdPatch.BindConfig,
            Patches.Performance.PortalPrefetchPatch.BindConfig,
            Patches.Performance.SnowPaintSavePatch.BindConfig,
            Patches.Performance.HourlyAssetUnloadPatch.BindConfig,
            Patches.Performance.ConfigWatcherPollingPatch.BindConfig,
            Patches.Correctness.RecipeGetAmountNrePatch.BindConfig,
            Patches.Correctness.ProjectileZeroVelocityPatch.BindConfig,
            Patches.Correctness.SpawnAreaNullPrefabPatch.BindConfig,
            Patches.Correctness.ZdoLoadDuplicatePatch.BindConfig,
            Patches.Correctness.RemoveObjectsNrePatch.BindConfig,
            Patches.Correctness.RemovedObjectTimerPatch.BindConfig,
            Patches.Correctness.EffectAreaPatch.BindConfig,
            Patches.Correctness.FuelLossPatch.BindConfig,
            Patches.Correctness.StationRefundPatch.BindConfig,
            Patches.Correctness.BossKeySharePatch.BindConfig,
            Patches.Correctness.ItemIconVariantPatch.BindConfig,
            Patches.Correctness.SendFailureLogSpamPatch.BindConfig,
            Patches.Correctness.ContainerLogSpamPatch.BindConfig,
            Patches.Correctness.MissingPrefabLogSpamPatch.BindConfig,
            Patches.Correctness.ContainerGridAlignmentPatch.BindConfig,
            Patches.Correctness.NegativeStaminaPatch.BindConfig,
            Patches.Correctness.ReceivedZdoDirtyPatch.BindConfig,
            Patches.Correctness.WaterColorSeamPatch.BindConfig,
            Patches.Correctness.AshlandsGrassTintPatch.BindConfig,
            Patches.Correctness.WaterDepthRefreshPatch.BindConfig,
            Patches.Correctness.ObjectDbNonItemPatch.BindConfig,
            Patches.Correctness.TamedPatrolPointPatch.BindConfig,
            Patches.Correctness.MapAutoClosePatch.BindConfig,
            Patches.Correctness.BiomeSectorLookupPatch.BindConfig,
            Patches.Correctness.DeadInstancePatch.BindConfig,
            Patches.Correctness.LostBundleLoadPatch.BindConfig,
            Patches.Correctness.LocationLoadBreakPatch.BindConfig,
            Patches.Correctness.EquipmentTextureErrorPatch.BindConfig,
            Patches.Correctness.UnkillableCreaturePatch.BindConfig,
            Patches.Correctness.ClothWindShelterPatch.BindConfig,
            Patches.Correctness.LoadingWaitPatch.BindConfig,
            Patches.Correctness.LostBedSpawnPointPatch.BindConfig,
            Patches.Correctness.LovePotionSpawnPatch.BindConfig,
            Patches.Correctness.PathfindingLinkLimitPatch.BindConfig,
            Patches.Correctness.PathfindingGroundOrderPatch.BindConfig,
            Patches.Correctness.GraphicsSettingsEventPatch.BindConfig,
            Patches.Correctness.LoopingSoundConcurrencyPatch.BindConfig,
            Patches.Correctness.GetAttackerGetZDOIDPatch.BindConfig,
            Patches.Correctness.DamageReactionOrderPatch.BindConfig,
            Patches.Correctness.StatusEffectRegenApplicationOrderPatch.BindConfig,
            Patches.Correctness.DoubleClickSoundPatch.BindConfig,
            Patches.Correctness.BuildMenuTabKeysPatch.BindConfig,
            Patches.Correctness.TeleportLightingPatch.BindConfig,
            Patches.Correctness.LightningFlashLightingPatch.BindConfig,
            Patches.Correctness.ShieldSkillCreditPatch.BindConfig,
            Patches.Correctness.ShieldToolDamagePatch.BindConfig,
            Patches.Correctness.SwitchFaceButtonGlyphPatch.BindConfig,
            Patches.Correctness.ScytheHarvestPatch.BindConfig,
            Patches.Correctness.RareDropPityPatch.BindConfig,
            Patches.Correctness.AntiStingPatch.BindConfig,
            Patches.Correctness.AoeLogSpamPatch.BindConfig,
            Patches.Correctness.RuinItemDespawnPatch.BindConfig,
            Patches.Correctness.SpawnInsideBasePatch.BindConfig,
            Patches.Correctness.SavedRotationRepairPatch.BindConfig,
            Patches.Correctness.FenceGateRainWearPatch.BindConfig,
            Patches.Correctness.RecipeDiscoveryPatch.BindConfig,
            Patches.Correctness.TreasureChestDiscoveryPatch.BindConfig,
            Patches.Correctness.ArmorStandCapeCrashPatch.BindConfig,
            Patches.Correctness.OldArmorStandSlotPatch.BindConfig,
            Patches.Correctness.ArmorStandPosePatch.BindConfig,
            Patches.Correctness.ZoneSpawnRollbackPatch.BindConfig,
            Patches.Correctness.DungeonRoomMixupPatch.BindConfig,
            Patches.Correctness.SleepSkipFrameRatePatch.BindConfig,
            Patches.Correctness.UnlockMessageRespawnPatch.BindConfig,
            Patches.Correctness.KallAspectPhasePatch.BindConfig,
            Patches.Correctness.FloatingRugPatch.BindConfig,
            Patches.Correctness.MiscountedStatsPatch.BindConfig,
            Patches.Correctness.ExploreDirectionPatch.BindConfig,
            Patches.Correctness.StatCreditPatch.BindConfig,
            Patches.Terrain.SeamlessNormalsPatch.BindConfig,
            Patches.Terrain.PaintSeamReconcilePatch.BindConfig,
            Patches.Terrain.HeightSeamReconcilePatch.BindConfig,
            Patches.Terrain.TerrainOpPaintFanoutPatch.BindConfig,
            Patches.Terrain.PaintSpreadOncePatch.BindConfig,
            Patches.Terrain.BiomeColorAliasPatch.BindConfig,
            Patches.Terrain.PlainsBorderShinePatch.BindConfig,
            Patches.Terrain.PaintMaskStridePatch.BindConfig,
            Patches.Terrain.TerrainCompNullHmapPatch.BindConfig,
            Patches.Terrain.TerrainCompDuplicatePatch.BindConfig,
        };

        private static readonly HashSet<Type> Unbound = new HashSet<Type>();

        // One at a time, so a fix whose settings a game update broke (a static field naming a removed
        // type, say) fails alone; ApplyPatches then leaves it unpatched.
        private static void BindFixConfig() {
            foreach (Action bind in FixBinders) {
                try {
                    bind();
                } catch (Exception ex) {
                    Unbound.Add(bind.Method.DeclaringType);
                    Logger.LogError($"Could not bind the settings of {bind.Method.DeclaringType?.Name}: {ex}");
                }
            }
        }

        /// <summary>True when the settings of the fix this patch class belongs to did not bind.</summary>
        internal static bool FailedToBind(Type patchClass) =>
            Unbound.Count > 0 && Unbound.Contains(FixRegistry.FixOf(patchClass) ?? patchClass);

        /// <summary>
        /// Binds a fix's on/off toggle. The description is prefixed with the side the fix runs on,
        /// read from the class's [PatchSide] attribute so the config and the patch gate cannot
        /// disagree. The side goes in the description rather than the section name so existing
        /// config files keep their keys. The toggle also reads the fix's mod API switch, so a fix
        /// marked [ModDisableable] that another mod turns off reads as off.
        /// </summary>
        public static FixToggle BindFixToggle(Type patchClass, string category, string key, bool value, string description, bool advanced = false) {
            ConfigEntry<bool> entry = BindServerConfig(
                category, key, value,
                PatchSideAttribute.Tag(PatchSideAttribute.Of(patchClass)) + " " + description,
                null, advanced);

            // The mod API reports a fix switched off here as Disabled.
            FixRegistry.RecordToggle(patchClass, entry);
            return new FixToggle(entry, FixRegistry.SwitchOf(patchClass));
        }

        // Server-synced, admin-only entries.

        public static ConfigEntry<bool> BindServerConfig(string category, string key, bool value, string description, AcceptableValueBase acceptableValues = null, bool advanced = false) {
            return cfg.Bind(category, key, value,
                new ConfigDescription(description, acceptableValues,
                    new ConfigurationManagerAttributes { IsAdminOnly = true, IsAdvanced = advanced }));
        }

        public static ConfigEntry<int> BindServerConfig(string category, string key, int value, string description, bool advanced = false, int valMin = 0, int valMax = 150) {
            return cfg.Bind(category, key, value,
                new ConfigDescription(description, new AcceptableValueRange<int>(valMin, valMax),
                    new ConfigurationManagerAttributes { IsAdminOnly = true, IsAdvanced = advanced }));
        }

        public static ConfigEntry<float> BindServerConfig(string category, string key, float value, string description, bool advanced = false, float valMin = 0, float valMax = 150) {
            return cfg.Bind(category, key, value,
                new ConfigDescription(description, new AcceptableValueRange<float>(valMin, valMax),
                    new ConfigurationManagerAttributes { IsAdminOnly = true, IsAdvanced = advanced }));
        }

        // Per-machine tuning, not server-synced: it describes this machine, not the world.
        public static ConfigEntry<float> BindClientConfig(string key, float value, string description, float valMin, float valMax, bool advanced = true) {
            return cfg.Bind("Client config", key, value,
                new ConfigDescription(description, new AcceptableValueRange<float>(valMin, valMax),
                    new ConfigurationManagerAttributes { IsAdvanced = advanced }));
        }

        // BepInEx lists an enum's values itself, so no acceptable-values range is needed.
        public static ConfigEntry<T> BindServerConfig<T>(string category, string key, T value, string description, bool advanced = false) where T : Enum {
            return cfg.Bind(category, key, value,
                new ConfigDescription(description, null,
                    new ConfigurationManagerAttributes { IsAdminOnly = true, IsAdvanced = advanced }));
        }
    }
}
