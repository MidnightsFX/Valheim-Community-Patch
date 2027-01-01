using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SoftReferenceableAssets;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Background Dungeon Generation: dungeons generated ahead of players build each room model only to destroy it.
    // Transpiles DungeonGenerator.PlaceRoom to build ghost-mode rooms as stand-ins of just Room and its connections.
    // Dungeons and camps in zones nobody has reached generate with a far smaller hitch and the same saved result.
    [PatchSide(Side.Server)]
    [ModDisableable]
    [HarmonyPatch(typeof(DungeonGenerator), "PlaceRoom",
        typeof(DungeonDB.RoomData), typeof(Vector3), typeof(Quaternion), typeof(RoomConnection), typeof(ZoneSystem.SpawnMode))]
    internal static class GhostDungeonStandInPatch {
        private const string FixName = "Fix Background Dungeon Generation";

        private static readonly MethodBase PlaceRoomTarget = AccessTools.Method(typeof(DungeonGenerator), "PlaceRoom",
            new[] { typeof(DungeonDB.RoomData), typeof(Vector3), typeof(Quaternion), typeof(RoomConnection), typeof(ZoneSystem.SpawnMode) });

        private static readonly TakeoverCheck Takeover = new TakeoverCheck(
            typeof(GhostDungeonStandInPatch),
            PlaceRoomTarget,
            HookKinds.BoolPrefixes | HookKinds.Postfixes | HookKinds.Transpilers,
            owners => $"Dungeon room placement is hooked by {owners}, which may read the room models, so " +
                      $"'{FixName}' stands down and builds them.");

        // Above zero while a ghost-mode PlaceRoom runs.
        private static int _ghostDepth;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(GhostDungeonStandInPatch));

        // Priority.Last: another mod's prefix can change the mode through a ref argument.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        private static void Prefix(ZoneSystem.SpawnMode mode, out bool __state) {
            __state = mode == ZoneSystem.SpawnMode.Ghost;
            if (__state) { _ghostDepth++; }
        }

        [HarmonyFinalizer]
        private static void Finalizer(bool __state) {
            if (__state) { _ghostDepth--; }
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
            PatchHelper.ReplaceCalls(
                instructions,
                AccessTools.Method(typeof(SoftReferenceUtility), nameof(SoftReferenceUtility.Instantiate),
                    new[] { typeof(SoftReference<GameObject>), typeof(Vector3), typeof(Quaternion), typeof(Transform) }),
                AccessTools.DeclaredMethod(typeof(GhostDungeonStandInPatch), nameof(RoomModel)),
                $"{FixName} (DungeonGenerator.PlaceRoom)", expected: 1, patched: original, fix: typeof(GhostDungeonStandInPatch));

        private static GameObject RoomModel(SoftReference<GameObject> prefab, Vector3 position, Quaternion rotation, Transform parent) {
            // A model that stays (or one the layout needs in full) is built by Fix Location Model
            // Placeholders, which falls back to the game's own clone.
            if (_ghostDepth <= 0) { return ModelTemplatePatch.RoomModel(prefab, position, rotation, parent); }

            // PlaceRoom loaded the prefab before calling here.
            GameObject asset = prefab.Asset;
            if (asset == null || ApiSwitch.Off || !CanStandIn(asset) || Takeover.TakenOver) {
                return ModelTemplatePatch.RoomModel(prefab, position, rotation, parent);
            }

            return BuildStandIn(asset, position, rotation, parent);
        }

        private static readonly Dictionary<int, bool> Eligible = new Dictionary<int, bool>();
        private static int _terrainLayer = -2;

        // A terrain-layer collider is the one part of a room model the generation can see besides
        // the layout data: the camp layouts probe the ground on that layer between placements.
        private static bool CanStandIn(GameObject asset) {
            int id = asset.GetInstanceID();
            if (Eligible.TryGetValue(id, out bool eligible)) { return eligible; }

            if (_terrainLayer == -2) { _terrainLayer = LayerMask.NameToLayer("terrain"); }

            eligible = asset.GetComponent<Room>() != null;
            if (eligible && _terrainLayer >= 0) {
                foreach (Collider collider in asset.GetComponentsInChildren<Collider>(true)) {
                    if (collider.gameObject.layer != _terrainLayer) { continue; }

                    eligible = false;
                    Logger.LogDebug($"{FixName}: room {asset.name} has a terrain-layer collider, so it is always built in full.");
                    break;
                }
            }

            Eligible[id] = eligible;
            return eligible;
        }

        private static readonly Dictionary<Transform, Transform> Mirrored = new Dictionary<Transform, Transform>();

        // Everything the layout, the door and end-cap passes and the saved room list read from a placed room.
        private static GameObject BuildStandIn(GameObject asset, Vector3 position, Quaternion rotation, Transform parent) {
            Transform source = asset.transform;

            // Instantiate(original, position, rotation, parent) places the copy in world space and
            // keeps the original's local scale.
            GameObject root = new GameObject(asset.name);
            Transform rootTransform = root.transform;
            rootTransform.SetParent(parent, false);
            rootTransform.SetPositionAndRotation(position, rotation);
            rootTransform.localScale = source.localScale;

            // Room.Awake runs here, before the copy, so it spawns no music volume.
            CopySerialized(asset.GetComponent<Room>(), root.AddComponent<Room>());

            // In hierarchy order, which is the order GetComponentsInChildren returns them in, so
            // the mirror lists the active ones in the same order as the model would.
            Mirrored.Clear();
            Mirrored[source] = rootTransform;
            foreach (RoomConnection connection in asset.GetComponentsInChildren<RoomConnection>(true)) {
                Transform mirror = Mirror(connection.transform);
                RoomConnection copy = mirror.gameObject.AddComponent<RoomConnection>();
                CopySerialized(connection, copy);
                copy.enabled = connection.enabled;
            }

            Mirrored.Clear();
            return root;
        }

        // The mirror of one object under the room, creating its ancestors first. New objects are
        // appended after their already-mirrored siblings, so sibling order follows the original.
        private static Transform Mirror(Transform source) {
            if (Mirrored.TryGetValue(source, out Transform mirror)) { return mirror; }

            Transform parent = Mirror(source.parent);

            GameObject copy = new GameObject(source.name);
            mirror = copy.transform;
            mirror.SetParent(parent, false);
            mirror.localPosition = source.localPosition;
            mirror.localRotation = source.localRotation;
            mirror.localScale = source.localScale;
            copy.SetActive(source.gameObject.activeSelf);

            Mirrored[source] = mirror;
            return mirror;
        }

        private static readonly Dictionary<Type, FieldInfo[]> SerializedFields = new Dictionary<Type, FieldInfo[]>();

        // The fields Instantiate copies: public ones not marked NonSerialized, and SerializeField
        // ones. Everything else keeps its initializer, as on an instantiated copy.
        private static void CopySerialized<T>(T from, T to) where T : MonoBehaviour {
            if (!SerializedFields.TryGetValue(typeof(T), out FieldInfo[] fields)) {
                List<FieldInfo> found = new List<FieldInfo>();
                for (Type type = typeof(T); type != null && type != typeof(MonoBehaviour); type = type.BaseType) {
                    foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) {
                        bool serialized = field.IsPublic
                            ? !field.IsNotSerialized
                            : field.IsDefined(typeof(SerializeField), false);
                        if (serialized) { found.Add(field); }
                    }
                }

                fields = found.ToArray();
                SerializedFields[typeof(T)] = fields;
            }

            foreach (FieldInfo field in fields) { field.SetValue(to, field.GetValue(from)); }
        }
    }
}
