using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Field Override Cost: ZNetView.LoadFields builds key strings and reflects over a component's fields for every object it spawns with field overrides.
    // Prefixes LoadFields to apply the same overrides from a per-component-type plan of key hashes and fields, built once.
    // Objects whose fields a world-editing mod overrides spawn without the string building and reflection.
    [PatchSide(Side.Both)]
    [ModDisableable]
    [HarmonyPatch(typeof(ZNetView))]
    internal static class LoadFieldsPlanPatch {
        private const string FixName = "Fix Field Override Cost";

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(LoadFieldsPlanPatch));

        // A mod that rewrites how overrides are read, or what they may set, gets the method as it made it.
        private static readonly TakeoverCheck Takeover = new TakeoverCheck(
            typeof(LoadFieldsPlanPatch),
            AccessTools.DeclaredMethod(typeof(ZNetView), nameof(ZNetView.LoadFields)),
            transpilers: true,
            owners => $"Field overrides are read by {owners}, so '{FixName}' stands down.");

        private static readonly int HasFieldsKey = "HasFields".GetStableHashCode();

        private enum Kind { Int, Float, Bool, Vec3, String, Prefab, Item }

        private struct Field {
            public FieldInfo Info;
            public int Key;
            public Kind Kind;
        }

        private sealed class Plan {
            public int HasFieldsKey;
            public Field[] Fields;
        }

        private static readonly Dictionary<Type, Plan> Plans = new Dictionary<Type, Plan>();

        // Exact types, as vanilla compares them: a subclass of ItemDrop is not settable.
        private static bool KindOf(Type type, out Kind kind) {
            if (type == typeof(int)) { kind = Kind.Int; return true; }
            if (type == typeof(float)) { kind = Kind.Float; return true; }
            if (type == typeof(bool)) { kind = Kind.Bool; return true; }
            if (type == typeof(Vector3)) { kind = Kind.Vec3; return true; }
            if (type == typeof(string)) { kind = Kind.String; return true; }
            if (type == typeof(GameObject)) { kind = Kind.Prefab; return true; }
            if (type == typeof(ItemDrop)) { kind = Kind.Item; return true; }
            kind = default;
            return false;
        }

        // Keys use the component's own type name, not the declaring type's, and a base field hidden by a
        // same-named one shares its key, so both are kept in GetFields' order as vanilla sets them.
        private static Plan PlanOf(Type type) {
            if (Plans.TryGetValue(type, out Plan plan)) { return plan; }

            List<Field> fields = new List<Field>();
            foreach (FieldInfo info in type.GetFields(BindingFlags.Instance | BindingFlags.Public)) {
                if (!KindOf(info.FieldType, out Kind kind)) { continue; }
                fields.Add(new Field { Info = info, Key = (type.Name + "." + info.Name).GetStableHashCode(), Kind = kind });
            }

            plan = new Plan { HasFieldsKey = ("HasFields" + type.Name).GetStableHashCode(), Fields = fields.ToArray() };
            Plans.Add(type, plan);
            return plan;
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(nameof(ZNetView.LoadFields))]
        private static bool LoadFieldsPrefix(ZNetView __instance, bool __runOriginal) {
            if (!__runOriginal || ApiSwitch.Off || Takeover.TakenOver) { return true; }

            ZDO zdo = __instance.GetZDO();
            if (!zdo.GetBool(HasFieldsKey)) { return false; }

            List<MonoBehaviour> components = ZNetView.m_tempComponents;
            __instance.gameObject.GetComponentsInChildren(components);
            foreach (MonoBehaviour component in components) {
                Plan plan = PlanOf(component.GetType());
                if (!zdo.GetBool(plan.HasFieldsKey)) { continue; }

                foreach (Field field in plan.Fields) { Apply(zdo, component, field); }
            }

            return false;
        }

        private static void Apply(ZDO zdo, MonoBehaviour component, Field field) {
            switch (field.Kind) {
                case Kind.Int:
                    if (zdo.GetInt(field.Key, out int i)) { field.Info.SetValue(component, i); }
                    break;
                case Kind.Float:
                    if (zdo.GetFloat(field.Key, out float f)) { field.Info.SetValue(component, f); }
                    break;
                case Kind.Bool:
                    if (zdo.GetBool(field.Key, out bool b)) { field.Info.SetValue(component, b); }
                    break;
                case Kind.Vec3:
                    if (zdo.GetVec3(field.Key, out Vector3 v)) { field.Info.SetValue(component, v); }
                    break;
                case Kind.String:
                    if (zdo.GetString(field.Key, out string s)) { field.Info.SetValue(component, s); }
                    break;
                case Kind.Prefab:
                    if (zdo.GetString(field.Key, out string prefabName)) {
                        GameObject prefab = ZNetScene.instance.GetPrefab(prefabName);
                        if ((object)prefab != null) { field.Info.SetValue(component, prefab); }
                    }
                    break;
                case Kind.Item:
                    if (zdo.GetString(field.Key, out string itemName)) {
                        GameObject prefab = ZNetScene.instance.GetPrefab(itemName);
                        ItemDrop item = (object)prefab != null ? prefab.GetComponent<ItemDrop>() : null;
                        if ((object)item != null) { field.Info.SetValue(component, item); }
                    }
                    break;
            }
        }
    }
}
