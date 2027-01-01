using BepInEx.Configuration;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Defeat keys go to the client owning the dying boss, not to who fought it, so group members miss Hildir's quest keys.
    // Prefixes and postfixes Character.OnDeath to broadcast the key by routed RPC, checked against the hit record.
    // Every nearby player who fought the boss gets its defeat key, whichever client owned it.
    // Provenance: Zen.ModLib (catalog), reimplemented with one globally registered RPC.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class BossKeySharePatch {
        internal static FixToggle Enabled;
        internal static ConfigEntry<float> MaxDistance;
        internal static ConfigEntry<bool> RequireHit;

        private const string FixName = "Share Boss Defeat Keys";
        private const string RpcName = "VCP_BossKillCredit";

        // Per-player progression mods decide who gets which key, refusing any the server did not grant them, so the
        // keys this hands out would only be refused and logged.
        private static readonly TakeoverCheck KeyControl = new TakeoverCheck(
            typeof(BossKeySharePatch),
            AccessTools.DeclaredMethod(typeof(Player), nameof(Player.AddUniqueKey), new[] { typeof(string) }),
            transpilers: true,
            owners => $"Player keys are controlled by {owners}, so '{FixName}' stands down and that mod decides who gets a boss's defeat key.");

        // Hildir's quest bosses are not flagged as bosses; their keys are the ones this exists for.
        private const string HildirBossKeyPrefix = "BossHildir";

        private sealed class Kill {
            public string Key;
            public Vector3 Position;
            public bool IsOwner;
            public bool RequireHit;
            public int TakeBackFrom = -1;
            public List<string> Hitters;
        }

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(BossKeySharePatch),
                ValConfig.SectionCorrectness,
                FixName,
                true,
                "Gives every nearby player credit for a boss kill, not only the player whose game owned the boss.");

            MaxDistance = ValConfig.BindServerConfig(
                ValConfig.SectionCorrectness,
                "Boss Defeat Key Range",
                300f,
                "How far from the boss a player can be when it dies and still be credited with the defeat key, in meters.",
                false, 0f, 2000f);

            RequireHit = ValConfig.BindServerConfig(
                ValConfig.SectionCorrectness,
                "Boss Defeat Key Requires Hit",
                true,
                "Credits a boss kill, Hildir's quest bosses included, only to players in range who hit it; off, everyone " +
                "in range is credited. The world key is set either way; needs Share Boss Defeat Keys on.");
        }

        // Game.Start is where vanilla registers its own routed RPCs. Guarded because
        // ZRoutedRpc.Register throws on a second registration.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Game), nameof(Game.Start))]
        private static void GameStartPostfix() {
            ZRoutedRpc rpc = ZRoutedRpc.instance;
            if (rpc == null) { return; }
            if (rpc.m_functions.ContainsKey(RpcName.GetStableHashCode())) { return; }

            rpc.Register<ZPackage>(RpcName, RPC_BossKillCredit);
        }

        private static void RPC_BossKillCredit(long sender, ZPackage pkg) {
            if (Enabled == null || !Enabled.Value || KeyControl.TakenOver) { return; }

            Player localPlayer = Player.m_localPlayer;
            if (localPlayer == null) { return; }

            try {
                string key = pkg.ReadString();
                Vector3 position = pkg.ReadVector3();
                bool requireHit = pkg.ReadBool();

                // The key is saved with the character, so only one a creature of this game or its mods gives is taken.
                if (!IsDefeatKey(key, out bool isBoss)) { return; }
                // Written so that a position that is not a number is out of range too.
                if (!(Utils.DistanceXZ(localPlayer.transform.position, position) <= MaxDistance.Value)) { return; }

                requireHit |= NeedsHit(key, isBoss);
                if (requireHit && !ListsPlayer(pkg, localPlayer.GetPlayerName())) { return; }

                localPlayer.AddUniqueKey(key);
            } catch (EndOfStreamException) {
                Logger.LogDebug($"{FixName}: ignored a boss kill message from peer {sender} that was cut short.");
            }
        }

        // More hitters than any server holds players.
        private const int MaxHitters = 128;

        private static bool ListsPlayer(ZPackage pkg, string name) {
            int count = pkg.ReadInt();
            if (count > MaxHitters) { return false; }

            for (int i = 0; i < count; i++) {
                if (pkg.ReadString() == name) { return true; }
            }

            return false;
        }

        private static bool NeedsHit(string key, bool isBoss) =>
            RequireHit.Value && (isBoss || key.StartsWith(HildirBossKeyPrefix, StringComparison.Ordinal));

        // Every defeat key a creature prefab sets, and whether a boss sets it. Read again when a mod adds prefabs.
        private static readonly Dictionary<string, bool> DefeatKeys = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static int _prefabsRead;

        private static bool IsDefeatKey(string key, out bool isBoss) {
            isBoss = false;
            ZNetScene scene = ZNetScene.instance;
            if (string.IsNullOrEmpty(key) || scene == null) { return false; }

            if (_prefabsRead != scene.m_namedPrefabs.Count) {
                _prefabsRead = scene.m_namedPrefabs.Count;
                DefeatKeys.Clear();
                foreach (GameObject prefab in scene.m_namedPrefabs.Values) {
                    if (prefab == null || !prefab.TryGetComponent(out Character character)) { continue; }

                    string defeatKey = character.m_defeatSetGlobalKey;
                    if (string.IsNullOrEmpty(defeatKey)) { continue; }

                    DefeatKeys.TryGetValue(defeatKey, out bool boss);
                    DefeatKeys[defeatKey] = boss || character.m_boss;
                }
            }

            return DefeatKeys.TryGetValue(key, out isBoss);
        }

        // Read before OnDeath runs: it destroys the boss's ZDO, and the hit record and ownership with it.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Character), nameof(Character.OnDeath))]
        private static void OnDeathPrefix(Character __instance, out Kill __state) {
            __state = null;
            if (Enabled == null || !Enabled.Value) { return; }

            string key = __instance.m_defeatSetGlobalKey;
            if (string.IsNullOrEmpty(key) || KeyControl.TakenOver) { return; }

            ZNetView nview = __instance.m_nview;
            if (nview == null || !nview.IsValid()) { return; }

            Kill kill = new Kill {
                Key = key,
                Position = __instance.transform.position,
                IsOwner = nview.IsOwner(),
                RequireHit = NeedsHit(key, __instance.IsBoss()),
            };

            if (kill.RequireHit) {
                ZDO zdo = nview.GetZDO();
                Player localPlayer = Player.m_localPlayer;

                // Vanilla queues the key on every client that runs OnDeath: the owner, and for a boss with a
                // death animation every client that plays it.
                if (localPlayer == null || !IsCredited(zdo, localPlayer, kill.Position)) {
                    kill.TakeBackFrom = Player.m_addUniqueKeyQueue.Count;
                }

                if (kill.IsOwner) {
                    kill.Hitters = Hitters(zdo);
                    Logger.LogDebug($"Boss kill {key}: {kill.Hitters.Count} player(s) hit it.");
                }
            }

            __state = kill;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Character), nameof(Character.OnDeath))]
        private static void OnDeathPostfix(Kill __state, bool __runOriginal) {
            if (__state == null || !__runOriginal) { return; }

            // The queue is only applied at the player's next spawn, so it can still hold this key from
            // an earlier kill the player was credited for; take back only the copy OnDeath just added.
            if (__state.TakeBackFrom >= 0) {
                List<string> queue = Player.m_addUniqueKeyQueue;
                int added = queue.LastIndexOf(__state.Key);
                if (added >= __state.TakeBackFrom) { queue.RemoveAt(added); }
            }
            if (__state.IsOwner) { Broadcast(__state); }
        }

        // A vanilla server still relays this: HandleRoutedRPC ignores an unknown hash and forwards the message as normal.
        private static void Broadcast(Kill kill) {
            if (ZRoutedRpc.instance == null) { return; }

            ZPackage pkg = new ZPackage();
            pkg.Write(kill.Key);
            pkg.Write(kill.Position);
            pkg.Write(kill.RequireHit);
            if (kill.RequireHit) {
                pkg.Write(kill.Hitters.Count);
                foreach (string name in kill.Hitters) { pkg.Write(name); }
            }

            ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, RpcName, pkg);
        }

        // The hit record: RPC_Damage marks every player who lands a hit on the boss, by name, and
        // OnDeath credits each of them with the kill in their stats. The marking hit counts even when
        // its fire or poison does the damage later, through a status effect that carries no attacker.
        private static bool HasHit(ZDO zdo, string playerName) {
            return zdo.GetBool(ZDOVars.s_attackers + playerName);
        }

        private static bool IsCredited(ZDO zdo, Player player, Vector3 bossPosition) {
            return Utils.DistanceXZ(player.transform.position, bossPosition) <= MaxDistance.Value
                && HasHit(zdo, player.GetPlayerName());
        }

        private static List<string> Hitters(ZDO zdo) {
            List<string> names = new List<string>();
            if (ZNet.instance == null) { return names; }

            foreach (ZNet.PlayerInfo info in ZNet.instance.GetPlayerList()) {
                if (HasHit(zdo, info.m_name)) { names.Add(info.m_name); }
            }
            return names;
        }
    }
}
