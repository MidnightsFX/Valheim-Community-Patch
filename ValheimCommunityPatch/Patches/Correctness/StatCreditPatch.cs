using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Correctness {
    // Chopping, mining, hits and kills are counted on the object's owner, and only when the owner did them.
    // Hooks on the tree, log, rock and creature damage handlers send the counts to the attacker's client once a second.
    // Every player gets the stats for their own work, and for the cooked food they take, whoever owns the area.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch]
    internal static class StatCreditPatch {
        internal static FixToggle Enabled;

        private const string StatsRpc = "VCP_StatCredit";
        private const string PlayerKillRpc = "VCP_PlayerKillCredit";

        // The game registers this on every cooking station and uses it only for the Frost Foundry.
        private const string CookedRpc = "RPC_SetCrafterStat";

        internal static void BindConfig() {
            Enabled = ValConfig.BindFixToggle(
                typeof(StatCreditPatch),
                ValConfig.SectionCorrectness,
                "Fix Multiplayer Stat Credit",
                true,
                "Counts trees, logs, rocks, hits, kills and cooked food for the player who did the work instead of only " +
                "for the player whose game owns the area; both players need the mod, except for cooked food, where only " +
                "the owner does.");
        }

        private static readonly FieldInfo LocalPlayerField = AccessTools.Field(typeof(Player), nameof(Player.m_localPlayer));
        private static readonly MethodInfo EqualityMethod =
            AccessTools.Method(typeof(Object), "op_Equality", new[] { typeof(Object), typeof(Object) });
        private static readonly MethodInfo IncrementMethod = AccessTools.Method(typeof(Game), nameof(Game.IncrementPlayerStat));
        private static readonly MethodInfo ItemCraftMethod = AccessTools.Method(typeof(PlayerProfile), nameof(PlayerProfile.IncrementStatItemCraft));

        private struct Entry {
            internal PlayerStatType Stat;
            internal bool Cheated;
        }

        private static readonly Dictionary<long, Dictionary<Entry, float>> Pending = new Dictionary<long, Dictionary<Entry, float>>();
        private static bool _sending;

        // Game.Start is where vanilla registers its own routed RPCs. Guarded because
        // ZRoutedRpc.Register throws on a second registration.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Game), nameof(Game.Start))]
        private static void GameStartPostfix() {
            Pending.Clear();
            _sending = false;

            ZRoutedRpc rpc = ZRoutedRpc.instance;
            if (rpc == null || rpc.m_functions.ContainsKey(StatsRpc.GetStableHashCode())) { return; }

            rpc.Register<ZPackage>(StatsRpc, RPC_StatCredit);
            rpc.Register<string, bool>(PlayerKillRpc, RPC_PlayerKillCredit);
        }

        // A player always owns their own character, so its owner is the player's client.
        private static bool IsRemotePlayer(Character character, out long peer) {
            peer = character is Player && character.m_nview != null && character.m_nview.IsValid()
                ? character.m_nview.GetZDO().GetOwner()
                : 0L;
            return peer != 0L && peer != ZDOMan.GetSessionID();
        }

        private static void Credit(long peer, PlayerStatType stat, float amount, bool cheated) {
            if (!Pending.TryGetValue(peer, out Dictionary<Entry, float> stats)) {
                Pending[peer] = stats = new Dictionary<Entry, float>();
            }

            Entry entry = new Entry { Stat = stat, Cheated = cheated };
            stats.TryGetValue(entry, out float sum);
            stats[entry] = sum + amount;

            if (_sending) { return; }
            _sending = true;
            Game.instance.StartCoroutine(SendPending());
        }

        private static IEnumerator SendPending() {
            yield return new WaitForSeconds(1f);

            foreach (KeyValuePair<long, Dictionary<Entry, float>> peer in Pending) {
                ZPackage pkg = new ZPackage();
                pkg.Write(peer.Value.Count);
                foreach (KeyValuePair<Entry, float> stat in peer.Value) {
                    pkg.Write((int)stat.Key.Stat);
                    pkg.Write(stat.Key.Cheated);
                    pkg.Write(stat.Value);
                }

                ZRoutedRpc.instance.InvokeRoutedRPC(peer.Key, StatsRpc, pkg);
            }

            Pending.Clear();
            _sending = false;
        }

        // One entry per shared stat, cheated and not, is well below this. Each takes nine bytes.
        private const int MaxEntries = 64;
        private const int EntrySize = 9;

        private static void RPC_StatCredit(long sender, ZPackage pkg) {
            if (!Enabled.Value || Game.instance == null || pkg.Size() < sizeof(int)) { return; }

            int count = pkg.ReadInt();
            if (count <= 0 || count > MaxEntries || pkg.Size() - pkg.GetPos() < count * EntrySize) { return; }

            bool cheatedTool = HasCheatedTool();
            for (int i = 0; i < count; i++) {
                PlayerStatType stat = (PlayerStatType)pkg.ReadInt();
                bool cheated = pkg.ReadBool();
                float amount = pkg.ReadSingle();
                if (IsSharedStat(stat) && amount > 0f && amount < 10000f) {
                    Game.instance.IncrementPlayerStat(stat, amount, cheated || cheatedTool);
                }
            }
        }

        private static void RPC_PlayerKillCredit(long sender, string victim, bool cheated) {
            if (!Enabled.Value || Game.instance == null || !IsPlayerOnServer(victim)) { return; }

            cheated |= HasCheatedTool();
            PlayerProfile profile = Game.instance.GetPlayerProfile();
            profile.IncrementStat(PlayerStatType.PlayerKills, 1f, cheated);
            profile.IncrementStatEnemy(victim, 1f, KillModifiers.MixedAndTotal, cheated);
        }

        // The name becomes a line in this player's saved kill list.
        private static bool IsPlayerOnServer(string name) {
            if (ZNet.instance == null) { return false; }

            foreach (ZNet.PlayerInfo info in ZNet.instance.GetPlayerList()) {
                if (info.m_name == name) { return true; }
            }

            return false;
        }

        // The owner cannot see another player's items, so each player checks their own.
        private static bool HasCheatedTool() =>
            Player.m_localPlayer != null && Player.m_localPlayer.GetInventory().CheatedDamagingItemEquipped();

        private static bool IsSharedStat(PlayerStatType stat) =>
            (stat >= PlayerStatType.TreeChops && stat <= PlayerStatType.MineTier5) ||
            stat == PlayerStatType.EnemyHits || stat == PlayerStatType.PlayerHits ||
            stat == PlayerStatType.EnemyKillsLastHits || stat == PlayerStatType.BossLastHits;

        // Who the counts after the last attacker check go to; 0 is this client's own player.
        private static long _creditTo;

        private static bool CountsFor(Character attacker) {
            _creditTo = 0L;
            if (attacker == Player.m_localPlayer) { return true; }

            return Enabled.Value && IsRemotePlayer(attacker, out _creditTo);
        }

        private static void Count(Game game, PlayerStatType stat, float amount, bool cheated) {
            if (_creditTo == 0L) {
                game.IncrementPlayerStat(stat, amount, cheated);
            } else {
                Credit(_creditTo, stat, amount, cheated);
            }
        }

        // Turns each "attacker == Player.m_localPlayer" into CountsFor and each count behind it into Count. Both or
        // neither: the check alone would count another player's work for the owner.
        private static IEnumerable<CodeInstruction> CreditAttacker(
            IEnumerable<CodeInstruction> instructions, string site, int counts, MethodBase original) {
            IEnumerable<CodeInstruction> checks = PatchHelper.ReplaceAllMatches(
                instructions,
                new[] { new CodeMatch(i => i.LoadsField(LocalPlayerField)), new CodeMatch(i => i.Calls(EqualityMethod)) },
                new[] { CodeInstruction.Call(typeof(StatCreditPatch), nameof(CountsFor)) },
                site, expected: 2, patched: original);
            if (ReferenceEquals(checks, instructions)) { return instructions; }

            IEnumerable<CodeInstruction> counted = PatchHelper.ReplaceCalls(
                checks, IncrementMethod, AccessTools.Method(typeof(StatCreditPatch), nameof(Count)),
                site, expected: counts, patched: original);
            return ReferenceEquals(counted, checks) ? instructions : counted;
        }

        // Priority.Last on all five: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(TreeBase), nameof(TreeBase.RPC_Damage))]
        private static IEnumerable<CodeInstruction> TreeTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            CreditAttacker(instructions, "TreeBase.RPC_Damage", 8, original);

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(TreeLog), nameof(TreeLog.RPC_Damage))]
        private static IEnumerable<CodeInstruction> LogTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            CreditAttacker(instructions, "TreeLog.RPC_Damage", 2, original);

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(MineRock), nameof(MineRock.RPC_Hit))]
        private static IEnumerable<CodeInstruction> RockTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            CreditAttacker(instructions, "MineRock.RPC_Hit", 8, original);

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(MineRock5), nameof(MineRock5.DamageArea))]
        private static IEnumerable<CodeInstruction> RockPartTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            CreditAttacker(instructions, "MineRock5.DamageArea", 8, original);

        // A prefix, not the rewrite above: the game also notes there that the local player has hit this creature.
        // Priority.Last and __runOriginal, so a hit another fix or mod drops is not counted.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Character), nameof(Character.RPC_Damage))]
        private static void HitPrefix(Character __instance, HitData hit, bool __runOriginal) {
            if (!__runOriginal || !Enabled.Value || !__instance.m_nview.IsOwner() || __instance.IsDebugFlying()) { return; }
            if (!IsRemotePlayer(hit.GetAttacker(), out long peer)) { return; }

            // The game throws these hits away a little further on.
            if (__instance.IsPlayer() && !__instance.IsPVPEnabled() && !hit.m_ignorePVP) { return; }

            Credit(peer, __instance.IsPlayer() ? PlayerStatType.PlayerHits : PlayerStatType.EnemyHits, 1f, false);
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Character), nameof(Character.OnDeath))]
        private static void DeathPrefix(Character __instance, bool __runOriginal) {
            if (!__runOriginal || !Enabled.Value || !__instance.m_nview.IsOwner()) { return; }
            if (!IsRemotePlayer(__instance.m_lastHit?.GetAttacker(), out long peer)) { return; }

            Credit(
                peer,
                __instance.IsBoss() ? PlayerStatType.BossLastHits : PlayerStatType.EnemyKillsLastHits,
                1f,
                __instance.m_nview.GetZDO().IsCheated());
        }

        // Player.OnDeath never calls the base method, which is where the game counts player kills.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Player), nameof(Player.OnDeath))]
        private static void PlayerDeathPrefix(Player __instance, bool __runOriginal) {
            if (!__runOriginal || !Enabled.Value || !__instance.m_nview.IsOwner()) { return; }
            if (!IsRemotePlayer(__instance.m_lastHit?.GetAttacker(), out long peer)) { return; }

            ZRoutedRpc.instance.InvokeRoutedRPC(
                peer, PlayerKillRpc, __instance.GetPlayerName(), __instance.m_nview.GetZDO().IsCheated());
        }

        private static CookingStation _station;
        private static long _taker;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CookingStation), nameof(CookingStation.RPC_RemoveDoneItem))]
        private static void TakePrefix(CookingStation __instance, long sender) {
            _station = __instance;
            _taker = sender;
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(CookingStation), nameof(CookingStation.RPC_RemoveDoneItem))]
        private static void TakeFinalizer() => _station = null;

        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(CookingStation), nameof(CookingStation.SpawnItem))]
        private static IEnumerable<CodeInstruction> CookedTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions, ItemCraftMethod, AccessTools.Method(typeof(StatCreditPatch), nameof(CountCooked)),
                "CookingStation.SpawnItem", expected: 1, patched: original);

        private static void CountCooked(PlayerProfile profile, string item, float amount, bool cheated) {
            if (!Enabled.Value || _station == null || _taker == ZDOMan.GetSessionID()) {
                profile.IncrementStatItemCraft(item, amount, cheated);
                return;
            }

            _station.m_nview.InvokeRPC(_taker, CookedRpc, _taker, item);
        }
    }
}
