using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Kall's Aspects kill each other, and at higher world or star levels his phase 2 outlives them, immune for good.
    // Hooks on Character.RPC_Damage drop friendly hits and share out phase 2's health; a scan ends a stuck phase 2.
    // Only players kill Aspects, and the last one, or a minute with none left, starts his final phase.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class KallAspectPhasePatch {
        internal static FixToggle Enabled;

        private const string FixName = "Fix Kall Aspect Phase";

        // Also named by the plugin's soft dependency, which loads SLS first so Prepare can see it.
        internal const string StarLevelSystemGuid = "MidnightsFX.StarLevelSystem";
        // From this version SLS runs its own copy of this fix, for its starred Kall, on every machine in the
        // world, which this mod need not be.
        // System.Version: the game declares a global Version class of its own.
        private static readonly System.Version StarLevelSystemKallVersion = new System.Version(1, 36, 0);

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(KallAspectPhasePatch),
                ValConfig.SectionCorrectness,
                FixName,
                true,
                "Stops Kall's Aspects hurting each other, makes each Aspect killed take an equal share of his " +
                "health, and starts his last phase once all of them are dead or none has been around for a minute " +
                "(inactive with Star Level System 1.36.0 or later, which does the same).");
        }

        private static bool _loggedStandDown;

        [HarmonyPrepare]
        private static bool Prepare() {
            if (!Chainloader.PluginInfos.TryGetValue(StarLevelSystemGuid, out PluginInfo sls)) { return true; }

            System.Version version = sls?.Metadata?.Version;
            if (version == null || version < StarLevelSystemKallVersion) { return true; }

            FixRegistry.MarkStoodDown(typeof(KallAspectPhasePatch), StarLevelSystemGuid);
            if (!_loggedStandDown) {
                _loggedStandDown = true;
                Logger.LogInfo(
                    $"Star Level System {version} is loaded and runs the same Kall Aspect fix, so '{FixName}' " +
                    "stands down and leaves it to SLS.");
            }

            return false;
        }

        // Phase 1's death effects spawn phase 2 and the first summon projectile.
        private const string PhaseOnePrefab = "FrozenKing";

        // On phase 2's ZDO, so a new owner carries on the count and every fight starts from zero. Star Level
        // System counts under the same key, so a fight carries on whichever of the two runs the fix.
        private static readonly int KillsKey = "VCP_KallAspectKills".GetStableHashCode();

        private static int _phaseTwo;
        private static readonly HashSet<int> Aspects = new HashSet<int>();
        private static bool _warned;

        // Followed through the prefabs rather than listed, so a rebalance of the summons carries over:
        // summon projectile, SpawnAbility, Aspect, and the projectiles in its death effects.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZNetScene), "Awake")]
        private static void FindPhase(ZNetScene __instance) {
            _phaseTwo = 0;
            Aspects.Clear();

            GameObject phaseOne = __instance.GetPrefab(PhaseOnePrefab);
            Character king = phaseOne != null ? phaseOne.GetComponent<Character>() : null;
            if (king != null) {
                var seen = new HashSet<GameObject>();
                var pending = new Stack<GameObject>();

                foreach (EffectList.EffectData effect in king.m_deathEffects.m_effectPrefabs) {
                    if (effect.m_prefab == null) { continue; }
                    if (effect.m_prefab.GetComponent<Character>() != null) {
                        _phaseTwo = effect.m_prefab.name.GetStableHashCode();
                    } else {
                        pending.Push(effect.m_prefab);
                    }
                }

                while (pending.Count > 0) {
                    GameObject prefab = pending.Pop();
                    if (prefab == null || !seen.Add(prefab)) { continue; }

                    Projectile projectile = prefab.GetComponent<Projectile>();
                    if (projectile != null) {
                        pending.Push(projectile.m_spawnOnHit);
                        foreach (GameObject spawn in projectile.m_randomSpawnOnHit) { pending.Push(spawn); }
                    }

                    SpawnAbility ability = prefab.GetComponent<SpawnAbility>();
                    if (ability != null && ability.m_spawnPrefab != null) {
                        foreach (GameObject spawn in ability.m_spawnPrefab) { pending.Push(spawn); }
                    }

                    Character aspect = prefab.GetComponent<Character>();
                    if (aspect != null) {
                        Aspects.Add(prefab.name.GetStableHashCode());
                        foreach (EffectList.EffectData effect in aspect.m_deathEffects.m_effectPrefabs) { pending.Push(effect.m_prefab); }
                    }
                }
            }

            if (_phaseTwo == 0 || Aspects.Count == 0) {
                _phaseTwo = 0;
                Aspects.Clear();
                if (!_warned) {
                    _warned = true;
                    Logger.LogWarning($"{FixName}: could not find Kall's summoning phase in the game data, so the fix stays off.");
                }
                return;
            }

            Logger.LogDebug($"{FixName}: Kall's summoning phase has {Aspects.Count} Aspects.");
        }

        private static bool IsPrefab(Character character, int hash) {
            ZNetView nview = character.m_nview;
            return nview != null && nview.IsValid() && nview.GetZDO().GetPrefab() == hash;
        }

        private static bool IsAspect(Character character) {
            ZNetView nview = character.m_nview;
            return nview != null && nview.IsValid() && Aspects.Contains(nview.GetZDO().GetPrefab());
        }

        // Dropping the whole RPC also drops the stagger, push and burning or poison the hit would have left.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Character), nameof(Character.RPC_Damage))]
        private static bool DropFriendlyFire(Character __instance, HitData hit) {
            if (Aspects.Count == 0 || !Enabled.Value || hit == null || !IsAspect(__instance)) { return true; }

            // Kall's side: other Aspects, the Elder Aspect's roots and Kall. The friend test vanilla area attacks use.
            Character attacker = hit.GetAttacker();
            return attacker == null || attacker.IsPlayer() || BaseAI.IsEnemy(attacker, __instance);
        }

        // Read before the original, which scales and resists the hit in place. Phase 2 takes only
        // NonPlayer damage, and an Aspect's death blast is spawned without an owner.
        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Character), nameof(Character.RPC_Damage))]
        private static void SpotDeathBlast(Character __instance, HitData hit, bool __runOriginal, out bool __state) {
            __state = __runOriginal && _phaseTwo != 0 && Enabled.Value && hit != null && !hit.HaveAttacker() &&
                      hit.m_damage.m_nonPlayer > 0f && IsPrefab(__instance, _phaseTwo) && __instance.m_nview.IsOwner() &&
                      __instance.GetHealth() > 0f;
        }

        // The game's own hit has landed first, so its damage number and effects stay; this only lowers
        // health to the share. Each blast is a fixed 1000, cut by world-level armor, while world level and
        // star levels multiply phase 2's health. Runs even when the game dropped the hit during a cutscene.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Character), nameof(Character.RPC_Damage))]
        private static void TakeShare(Character __instance, bool __state) {
            if (!__state || __instance.IsDead() || !__instance.m_nview.IsValid()) { return; }

            ZDO zdo = __instance.m_nview.GetZDO();
            int kills = zdo.GetInt(KillsKey) + 1;
            zdo.Set(KillsKey, kills);

            int total = Aspects.Count;
            float health = __instance.GetHealth();
            float share = kills >= total ? 0f : __instance.GetMaxHealth() * (1f - (float)kills / total);

            Logger.LogDebug($"{FixName}: Aspect {kills} of {total} is dead; Kall's health {health:0} -> {Mathf.Min(health, share):0}.");
            if (health <= share) { return; }

            // CheckDeath runs every owner tick, so zero health finishes the phase and spawns the next.
            __instance.SetHealth(share);
            if (kills >= total) {
                Logger.LogInfo($"{FixName}: all {total} of Kall's Aspects are dead; ended his summoning phase, which the game would have left at {health:0} health.");
            }
        }

        // Ends a phase 2 that has no Aspect left to summon or kill: one stuck before the fix was installed,
        // one whose chain broke (an Aspect killed while still rising drops its summon below the terrain),
        // or one an Aspect's blast missed. A working chain is never this long without an Aspect loaded:
        // the next one appears about 4 s after the last dies.
        private const float RescueAfterSeconds = 60f;
        private const float RescueCheckSeconds = 1f;

        private static float _nextRescueCheck;

        // Owned phase 2 instances by when an Aspect was last loaded, or when this game took them over.
        private static readonly Dictionary<Character, float> QuietSince = new Dictionary<Character, float>();
        private static readonly List<Character> Owned = new List<Character>();
        private static readonly List<Character> Gone = new List<Character>();

        // Far enough for an Aspect that fell or was led out of the loaded area, near enough to leave out another fight's.
        private const float UnloadedAspectRange = 320f;

        private static bool HasUnloadedAspect(Vector3 center) {
            Vector3 reach = new Vector3(UnloadedAspectRange, 0f, UnloadedAspectRange);
            Vector2s low = ZoneSystem.GetZone(center - reach);
            Vector2s high = ZoneSystem.GetZone(center + reach);
            for (int y = low.y; y <= high.y; y++) {
                for (int x = low.x; x <= high.x; x++) {
                    List<ZDO> zdos = ZDOMan.instance.m_objectsBySector[ZoneSystem.SectorToIndex(x, y).Sector];
                    if (zdos == null) { continue; }

                    foreach (ZDO zdo in zdos) {
                        // A creature that has never been hurt has no saved health.
                        if (Aspects.Contains(zdo.GetPrefab()) && zdo.GetFloat(ZDOVars.s_health, 1f) > 0f &&
                            Utils.DistanceXZ(zdo.GetPosition(), center) <= UnloadedAspectRange) {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        internal static void OnWorldClosed() {
            QuietSince.Clear();
            Owned.Clear();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ZDOMan), nameof(ZDOMan.Update))]
        private static void RescueStuckPhase() {
            if (_phaseTwo == 0 || !Enabled.Value) { return; }

            // Game time, so a paused game does not count toward the wait.
            float now = Time.time;
            if (now < _nextRescueCheck) { return; }
            _nextRescueCheck = now + RescueCheckSeconds;

            // Any loaded Aspect holds the rescue off, near Kall or not.
            bool anyAspect = false;
            Owned.Clear();
            foreach (Character character in Character.GetAllCharacters()) {
                ZNetView nview = character.m_nview;
                if (nview == null || !nview.IsValid()) { continue; }

                int prefab = nview.GetZDO().GetPrefab();
                if (prefab == _phaseTwo) {
                    if (nview.IsOwner() && !character.IsDead() && character.GetHealth() > 0f) { Owned.Add(character); }
                } else if (Aspects.Contains(prefab)) {
                    anyAspect = true;
                }
            }

            foreach (Character king in Owned) {
                if (anyAspect || !QuietSince.TryGetValue(king, out float since)) {
                    QuietSince[king] = now;
                    continue;
                }
                if (now - since < RescueAfterSeconds) { continue; }
                if (HasUnloadedAspect(king.transform.position)) {
                    QuietSince[king] = now;
                    continue;
                }

                int kills = king.m_nview.GetZDO().GetInt(KillsKey);
                Logger.LogInfo($"{FixName}: Kall's summoning phase had no Aspect left for {RescueAfterSeconds:0} s, with {kills} of " +
                               $"{Aspects.Count} Aspect deaths counted; ended it at {king.GetHealth():0} health.");
                king.SetHealth(0f);
                QuietSince.Remove(king);
            }

            if (QuietSince.Count > Owned.Count) {
                foreach (Character king in QuietSince.Keys) {
                    if (!Owned.Contains(king)) { Gone.Add(king); }
                }
                foreach (Character king in Gone) { QuietSince.Remove(king); }
                Gone.Clear();
            }
        }
    }
}
