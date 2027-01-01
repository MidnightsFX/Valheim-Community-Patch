using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace ValheimCommunityPatch.Patches.Performance {
    // Fix Minimap Fog Upload: Minimap.Explore uploads the whole 8 MiB fog texture each time exploring reveals ground.
    // Transpiles Explore's Texture2D.Apply call to upload only the scanned square, via a staging texture and GPU copy.
    // Exploring no longer causes a periodic hitch on the main and render threads.
    [PatchSide(Side.Client)]
    [ModDisableable]
    [HarmonyPatch(typeof(Minimap), "Explore", typeof(Vector3), typeof(float))]
    internal static class MinimapFogUploadPatch {
        private const string FixName = "Fix Minimap Fog Upload";

        // The explore square is 2 * ceil(radius / pixelSize) + 1 pixels; vanilla's is about 19.
        private const int MaxStage = 256;

        private static readonly MethodInfo ApplyMethod =
            AccessTools.Method(typeof(Texture2D), nameof(Texture2D.Apply), Type.EmptyTypes);

        private static readonly MethodInfo UploadMethod =
            AccessTools.Method(typeof(MinimapFogUploadPatch), nameof(UploadExplored));

        private static Texture2D _stage;
        private static bool _failed;

        private static readonly FixSwitch ApiSwitch = FixRegistry.SwitchOf(typeof(MinimapFogUploadPatch));

        // Whether a fog texture can be served, decided once per texture: a new world makes a new one.
        private static Texture2D _checkedFog;
        private static bool _usable;
        private static int _bytesPerPixel;

        // A failure can be the map's own, so the next world tries again.
        [HarmonyPatch(typeof(Minimap), "OnDestroy")]
        internal static class MapClosedHook {
            [HarmonyPostfix]
            private static void Postfix() {
                _checkedFog = null;
                _failed = false;
                if (_stage != null) { UnityEngine.Object.Destroy(_stage); }
                _stage = null;
            }
        }

        // Priority.Last: see ValheimCommunityPatch.ApplyPatches.
        [HarmonyTranspiler]
        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> codes = PatchHelper.Copy(instructions);

            int replaced = 0;
            for (int i = 0; i < codes.Count; i++) {
                if (!codes[i].Calls(ApplyMethod)) { continue; }

                // Stack [fog] -> [fog, this, p, radius] -> UploadExplored(fog, this, p, radius).
                // The Apply instruction becomes the first load, so its labels stay put.
                codes[i].opcode = OpCodes.Ldarg_0;
                codes[i].operand = null;
                codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_1));
                codes.Insert(i + 2, new CodeInstruction(OpCodes.Ldarg_2));
                codes.Insert(i + 3, new CodeInstruction(OpCodes.Call, UploadMethod));
                replaced++;
                i += 3;
            }

            if (replaced != 1) {
                PatchHelper.LogStandDown("Minimap.Explore", $"expected 1 fog texture Apply call, found {replaced}", original, fix: typeof(MinimapFogUploadPatch));
                return instructions;
            }

            return codes;
        }

        // The texture's CPU data stays the source of truth: Explore writes it with SetPixel as before, and every
        // other full Apply (map load, map table, console commands) sends all of it, so the two never disagree.
        // A mod writing fog pixels without its own Apply was never shown promptly by vanilla either.
        private static void UploadExplored(Texture2D fog, Minimap map, Vector3 p, float radius) {
            if (_failed || ApiSwitch.Off || !Usable(fog, map)) {
                fog.Apply();
                return;
            }

            try {
                // The square vanilla's loop scanned, which holds every pixel it can have revealed.
                int reach = (int)Mathf.Ceil(radius / map.m_pixelSize);
                map.WorldToPixel(p, out int px, out int py);

                int size = map.m_textureSize;
                int x0 = Math.Max(px - reach, 0), x1 = Math.Min(px + reach, size - 1);
                int y0 = Math.Max(py - reach, 0), y1 = Math.Min(py + reach, size - 1);
                int width = x1 - x0 + 1, height = y1 - y0 + 1;

                if (reach < 0 || width <= 0 || height <= 0 || width > MaxStage || height > MaxStage) {
                    fog.Apply();
                    return;
                }

                if (!EnsureStage(fog, Math.Max(width, height))) {
                    fog.Apply();
                    return;
                }

                NativeArray<byte> source = fog.GetPixelData<byte>(0);
                NativeArray<byte> stage = _stage.GetPixelData<byte>(0);
                int rowBytes = width * _bytesPerPixel;
                for (int row = 0; row < height; row++) {
                    NativeArray<byte>.Copy(
                        source, ((y0 + row) * size + x0) * _bytesPerPixel,
                        stage, row * _stage.width * _bytesPerPixel,
                        rowBytes);
                }

                _stage.Apply(false, false);
                Graphics.CopyTexture(_stage, 0, 0, 0, 0, width, height, fog, 0, 0, x0, y0);
            } catch (Exception ex) {
                _failed = true;
                Logger.LogWarning(
                    $"{FixName}: a partial map fog upload failed, so the game's full upload is used for " +
                    $"the rest of this world's session. {ex.GetType().Name}: {ex.Message}");
                fog.Apply();
            }
        }

        private static bool Usable(Texture2D fog, Minimap map) {
            if (ReferenceEquals(fog, _checkedFog)) { return _usable; }

            _checkedFog = fog;
            _usable = false;

            string reason = null;
            int size = map.m_textureSize;
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0) {
                reason = "this graphics device cannot copy between textures";
            } else if (fog.mipmapCount != 1) {
                reason = "the map fog texture has mipmaps";
            } else if (!fog.isReadable) {
                reason = "the map fog texture is not readable";
            } else if (fog.width != size || fog.height != size) {
                reason = "the map fog texture is not the map's size";
            } else {
                int bytes = fog.GetPixelData<byte>(0).Length;
                int pixels = size * size;
                if (pixels <= 0 || bytes % pixels != 0 || bytes / pixels <= 0) {
                    reason = "the map fog texture's format is not one whole number of bytes per pixel";
                } else {
                    _bytesPerPixel = bytes / pixels;
                }
            }

            if (reason != null) {
                Logger.LogInfo($"{FixName}: {reason}, so the game's full upload is used for this map.");
                return false;
            }

            _usable = true;
            return true;
        }

        // Grown to the next power of two that fits, never shrunk; recreated if the format changes.
        private static bool EnsureStage(Texture2D fog, int needed) {
            if (_stage != null && _stage.graphicsFormat == fog.graphicsFormat && _stage.width >= needed) { return true; }

            int stageSize = 16;
            while (stageSize < needed) { stageSize *= 2; }

            if (_stage != null) { UnityEngine.Object.Destroy(_stage); }

            _stage = new Texture2D(stageSize, stageSize, fog.graphicsFormat, TextureCreationFlags.None) {
                name = "VCP map fog stage",
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };

            if (_stage.graphicsFormat == fog.graphicsFormat && _stage.mipmapCount == 1) { return true; }

            _failed = true;
            Logger.LogInfo($"{FixName}: a staging texture in the map fog's format is not available, so the " +
                           "game's full upload is used for the rest of the session.");
            return false;
        }
    }
}
