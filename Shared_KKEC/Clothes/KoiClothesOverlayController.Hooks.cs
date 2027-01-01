using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ChaCustom;
using ExtensibleSaveFormat;
using HarmonyLib;
using KKAPI.Chara;
using KKAPI.Maker;
using KKAPI.Utilities;
using KoiSkinOverlayX;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace KoiClothesOverlayX
{
    public partial class KoiClothesOverlayController
    {
        internal static class Hooks
        {
            public static void Init()
            {
                Harmony.CreateAndPatchAll(typeof(Hooks), nameof(KoiClothesOverlayController));

#if EC
                ExtendedSave.CardBeingImported += importedData =>
                {
                    if (importedData.TryGetValue(KoiClothesOverlayMgr.GUID, out var pluginData) && pluginData != null)
                    {
                        var dic = ReadOverlayExtData(pluginData);
                        var dicResize = ReadTextureSizeOverrideExtData(pluginData) ?? new Dictionary<KoikatsuCharaFile.ChaFileDefine.CoordinateType, Dictionary<string, int>>(0);

                        // Only keep 1st coord
                        foreach (var coordKey in dic.Keys.ToList())
                        {
                            if (coordKey != 0)
                            {
#if DEBUG
                                UnityEngine.Debug.Log("Removing coord " + coordKey);
#endif
                                dic.Remove(coordKey);
                                dicResize.Remove(coordKey);
                            }
                            else
                            {
                                var group = dic[coordKey];
                                dicResize.TryGetValue(coordKey, out var groupResize);
                                if (group == null)
                                {
                                    dic.Remove(coordKey);
                                    continue;
                                }
                                if (groupResize == null)
                                    dicResize.Remove(coordKey);
#if EC
                                // Convert shoe overlays to EC format (1 pair instead of 2)
                                if (group.TryGetValue("ct_shoes_outer", out var data))
                                {
                                    group["ct_shoes"] = data;
                                    group.Remove("ct_shoes_outer");
                                }
#endif
                                // Neither EC or KKS use inner shoes
                                group.Remove("ct_shoes_inner");
                                groupResize?.Remove("ct_shoes_inner");
                            }
                        }

                        CleanupTextureList(dic);
                        CleanupTextureList(dicResize);

                        if (dic.Count > 0)
                            SetOverlayExtData(dic, pluginData);
                        if (dicResize.Count > 0)
                            SetTextureSizeOverrideExtData(dicResize, pluginData);
                        if (dic.Count == 0 && dicResize.Count == 0)
                            importedData.Remove(KoiClothesOverlayMgr.GUID);
                    }
                };
#elif KKS
                ExtendedSave.CardBeingImported += (data, mapping) =>
                {
                    if (data.TryGetValue(KoiClothesOverlayMgr.GUID, out var pluginData) && pluginData != null)
                    {
                        var dic = ReadOverlayExtData(pluginData);
                        var dicResize = ReadTextureSizeOverrideExtData(pluginData) ?? new Dictionary<ChaFileDefine.CoordinateType, Dictionary<string, int>>(0);;
                        // Map coords into a new dictionary based on the mapping
                        var outDic = new Dictionary<ChaFileDefine.CoordinateType, Dictionary<string, ClothesTexData>>(dic.Count);
                        var outDicResize = new Dictionary<ChaFileDefine.CoordinateType, Dictionary<string, int>>(dicResize.Count);
                        foreach (var map in mapping)
                        {
                            // Discard unused
                            if (map.Value == null) continue;

                            dic.TryGetValue((ChaFileDefine.CoordinateType) map.Key, out var value);
                            if (value != null)
                            {
                                // KKS doesn't have inner shoes
                                value.Remove("ct_shoes_inner");
                                outDic[(ChaFileDefine.CoordinateType) map.Value.Value] = value;
                            }
                            dicResize.TryGetValue((ChaFileDefine.CoordinateType)map.Key, out var valueResize);
                            if (valueResize != null)
                            {
                                // KKS doesn't have inner shoes
                                valueResize.Remove("ct_shoes_inner");
                                outDicResize[(ChaFileDefine.CoordinateType)map.Value.Value] = valueResize;
                            }
                        }

                        CleanupTextureList(outDic);
                        CleanupTextureList(outDicResize);

                        // Overwrite with the new dictionary
                        if (outDic.Count > 0)
                            SetOverlayExtData(outDic, pluginData);
                        if (outDicResize.Count > 0)
                            SetTextureSizeOverrideExtData(outDicResize, pluginData);
                        if(outDic.Count == 0 && outDicResize.Count == 0)
                            data.Remove(KoiClothesOverlayMgr.GUID);
                    }
                };
#endif
            }

            #region Main tex overlays

            [HarmonyPostfix]
            [HarmonyPatch(typeof(ChaControl), nameof(global::ChaControl.ChangeCustomClothes))]
            public static void ChangeCustomClothesPostHook(ChaControl __instance, bool main, int kind)
            {
                var controller = __instance.GetComponent<KoiClothesOverlayController>();
                if (controller == null) return;

                var clothesCtrl = GetCustomClothesComponent(__instance, main, kind);
                if (clothesCtrl == null) return;

                // Clean up no longer used textures when switching between top clothes with 3 parts and 1 part
                if (MakerAPI.InsideMaker && controller.CurrentOverlayTextures != null)
                {
                    List<KeyValuePair<string, ClothesTexData>> toRemoveList = null;
                    if (main && kind == 0)
                        toRemoveList = controller.CurrentOverlayTextures.Where(x => KoiClothesOverlayMgr.SubClothesNames.Contains(GetRealId(x.Key)) && !x.Value.IsEmpty()).ToList();
                    else if (!main)
                        toRemoveList = controller.CurrentOverlayTextures.Where(x => KoiClothesOverlayMgr.MainClothesNames[0] == GetRealId(x.Key) && !x.Value.IsEmpty()).ToList();

                    if (toRemoveList != null && toRemoveList.Count > 0)
                    {
                        var removedTextures = toRemoveList.Count(x => x.Value.TextureBytes != null);
                        if (removedTextures > 0)
                            KoiSkinOverlayMgr.Logger.LogMessage($"Removing {removedTextures} no longer used overlay texture(s)");

                        foreach (var toRemove in toRemoveList)
                            controller.GetOverlayTex(toRemove.Key, false)?.Clear();

                        controller.CleanupTextureList();
                    }
                }

                controller.ApplyOverlays(clothesCtrl);
            }

            private static ChaClothesComponent GetCustomClothesComponent(ChaControl chaControl, bool main, int kind)
            {
                // for top clothes it fires once at start with first bool true (main load), then for each subpart with bool false
                // if true, objClothes are used, if false objParts                
                return main ? chaControl.GetCustomClothesComponent(kind) : chaControl.GetCustomClothesSubComponent(kind);
            }

            public static Texture GetMainTex(KoiClothesOverlayController controller, string clothesId)
            {
                if (GetKindIdsFromClothesId(clothesId, out int? part, out int? subPart))
                {
                    var listInfo = subPart == null ? controller.ChaControl.infoClothes[(int)part] : controller.ChaControl.infoParts[(int)subPart];
                    var manifest = listInfo.GetInfo(ChaListDefine.KeyType.MainManifest);

                    var mainAb = listInfo.GetInfo(ChaListDefine.KeyType.MainAB);
                    var ab = listInfo.GetInfo(ChaListDefine.KeyType.MainTexAB);
                    var texString = listInfo.GetInfo(ChaListDefine.KeyType.MainTex);

                    if (texString == "0")
                    {
                        ab = listInfo.GetInfo(ChaListDefine.KeyType.MainTex02AB);
                        texString = listInfo.GetInfo(ChaListDefine.KeyType.MainTex02);
                    }
                    if (texString == "0")
                    {
                        ab = listInfo.GetInfo(ChaListDefine.KeyType.MainTex03AB);
                        texString = listInfo.GetInfo(ChaListDefine.KeyType.MainTex03);
                    }
                    ab = ab == "0" ? mainAb : ab;

                    return CommonLib.LoadAsset<Texture2D>(ab, texString, false, manifest);
                }
                throw new Exception($"Failed to get MainTex with id:{clothesId}");
            }
            #endregion

            #region Body masks

            [HarmonyPrefix]
            [HarmonyPatch(typeof(Material), nameof(Material.SetTexture), new[] { typeof(int), typeof(Texture) })]
            public static void BodyMaskHook(Material __instance, int nameID, ref Texture value)
            {
                if (nameID == ChaShader._AlphaMask)
                {
                    if (__instance != null && __instance.HasProperty(nameID) &&
                        !HasAlphaMaskProperty(__instance.shader != null ? __instance.shader.name : null))
                    {
                        value = Texture2D.whiteTexture;
                        return;
                    }
                    var tex = FindBodyMask(__instance);
                    if (tex != null)
                        value = tex;
                }
            }

            private static FieldInfo _loadedManifestsField;
            private static PropertyInfo _manifestStringProp;
            private static System.Collections.ICollection _cachedManifests;
            private static Dictionary<string, bool> _alphaMaskProps;
            private static int _indexedCount = -1;

            /// <summary>
            /// Check the shader's zipmod manifest for a declared AlphaMask property.
            /// Vanilla shaders are treated as having AlphaMask. Index built once, O(1) lookups.
            /// </summary>
            private static bool HasAlphaMaskProperty(string shaderName)
            {
                if (string.IsNullOrEmpty(shaderName)) return true;
                try
                {
                    if (_loadedManifestsField == null || _manifestStringProp == null)
                    {
                        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                        {
                            if (asm.GetName().Name != "Sideloader") continue;
                            var st = asm.GetType("Sideloader.Sideloader");
                            var mt = asm.GetType("Sideloader.Manifest");
                            if (st != null) _loadedManifestsField = st.GetField("LoadedManifests",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                            if (mt != null) _manifestStringProp = mt.GetProperty("ManifestString",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            break;
                        }
                    }
                    if (_loadedManifestsField == null || _manifestStringProp == null) return true;
                    var list = _cachedManifests;
                    if (list == null)
                    {
                        list = _loadedManifestsField.GetValue(null) as System.Collections.ICollection;
                        if (list == null || list.Count == 0) return true;
                        _cachedManifests = list;
                    }
                    if (_alphaMaskProps == null || _indexedCount != list.Count)
                    {
                        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
                        foreach (object manifest in list)
                        {
                            string xml = _manifestStringProp.GetValue(manifest, null) as string;
                            if (xml == null) continue;
                            int p = 0;
                            while ((p = xml.IndexOf("<Shader Name=\"", p, StringComparison.Ordinal)) >= 0)
                            {
                                int ns = p + 14;
                                int ne = xml.IndexOf('"', ns);
                                if (ne < 0) break;
                                int end = xml.IndexOf("</Shader>", ne, StringComparison.Ordinal);
                                if (end < 0) break;
                                string name = xml.Substring(ns, ne - ns);
                                bool has = xml.IndexOf("<Property Name=\"AlphaMask\"", ne, StringComparison.Ordinal) < end;
                                bool prev;
                                map[name] = map.TryGetValue(name, out prev) ? (prev || has) : has;
                                p = end + 9;
                            }
                        }
                        _alphaMaskProps = map;
                        _indexedCount = list.Count;
                    }
                    bool declared;
                    return _alphaMaskProps.TryGetValue(shaderName, out declared) ? declared : true;
                }
                catch (Exception) { }
                return true;
            }


            private static Texture2D FindBodyMask(Material mat)
            {
                if (mat == null) return null;

                var registration = CharacterApi.GetRegisteredBehaviour(typeof(KoiClothesOverlayController));
                if (registration == null) throw new ArgumentNullException(nameof(registration));
                foreach (var controller in registration.Instances.Cast<KoiClothesOverlayController>())
                {
                    // No clothes on
                    if (controller.ChaControl.objClothes[0] == null)
                        continue;

                    if (controller.ChaControl.customMatBody == mat)
                        return GetBodyMask(controller, MaskKind.BodyMask);

                    if (controller.ChaControl.rendBra != null && controller.ChaControl.rendBra.Any(r => r != null && r.material == mat))
                        return GetBodyMask(controller, MaskKind.BraMask);

                    if (controller.ChaControl.rendInner != null && controller.ChaControl.rendInner.Any(r => r != null && r.material == mat))
                        return GetBodyMask(controller, MaskKind.InnerMask);
                }

                return null;
            }

            private static Texture2D GetBodyMask(KoiClothesOverlayController controller, MaskKind kind)
            {
                var newMask = controller.GetOverlayTex(kind.ToString(), false)?.Texture;
                if (newMask != null)
                {
                    // the field is needed for dumping, doesn't seem to be necessary to overwrite with the custom tex
                    //Traverse maskField = GetMaskField(controller, kind);
                    //maskField.SetValue(newMask);
                    return newMask;
                }
                return null;
            }

            public static Texture GetMask(KoiClothesOverlayController controller, MaskKind kind)
            {
                switch (kind)
                {
                    case MaskKind.BodyMask:
                        return controller.ChaControl.texBodyAlphaMask;
                    case MaskKind.InnerMask:
                        return controller.ChaControl.texInnerAlphaMask;
                    case MaskKind.BraMask:
                        return controller.ChaControl.texBraAlphaMask;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
                }
            }

            #endregion

            #region Colormasks
            [HarmonyPostfix]
            [HarmonyWrapSafe]
            [HarmonyPatch(typeof(ChaControl), nameof(ChaControl.InitBaseCustomTextureClothes))]
            public static void InitBaseCustomTextureClothesPostHook(ChaControl __instance, bool main, int parts)
            {
                var updated = false;
                var clothesId = GetClothesIdFromKind(main, parts);
                clothesId = main ? MakeColormaskId(clothesId) : MakeColormaskId(clothesId);

                var controller = __instance.GetComponent<KoiClothesOverlayController>();

                for (int i = 0; i < 3; i++)
                {
                    var tex = controller.GetOverlayTex(clothesId, false)?.Texture;
                    if (tex != null)
                    {
                        if (main && parts < __instance.ctCreateClothes.GetLength(0) && i < __instance.ctCreateClothes.GetLength(1) && __instance.ctCreateClothes[parts, i] != null)
                        {
                            updated = true;
                            __instance.ctCreateClothes[parts, i].SetTexture(ChaShader._ColorMask, tex);
                        }
                        else if (parts < __instance.ctCreateClothesSub.GetLength(0) && i < __instance.ctCreateClothesSub.GetLength(1) && __instance.ctCreateClothesSub[parts, i] != null)
                        {
                            updated = true;
                            __instance.ctCreateClothesSub[parts, i].SetTexture(ChaShader._ColorMask, tex);
                        }
                    }
                }

                if (updated)
                {
                    // Make sure any patterns are applied again
                    if (__instance.nowCoordinate.clothes.parts[parts].colorInfo.Any(x => x.pattern > 0))
                        __instance.ChangeCustomClothes(
                                main,
                                parts,
                                false,
                                __instance.nowCoordinate.clothes.parts[parts].colorInfo[0].pattern > 0,
                                __instance.nowCoordinate.clothes.parts[parts].colorInfo[1].pattern > 0,
                                __instance.nowCoordinate.clothes.parts[parts].colorInfo[2].pattern > 0,
                                __instance.nowCoordinate.clothes.parts[parts].colorInfo[3].pattern > 0
                            );
                    if (main)
                    {
                        // Since a custom color mask is now used, enable all color fields to actually make full use of it.
                        var clothesComponent = __instance.GetCustomClothesComponent(parts);
                        clothesComponent.useColorN01 = true;
                        clothesComponent.useColorN02 = true;
                        clothesComponent.useColorN03 = true;
                    }
                    else
                    {
                        foreach (var clothesComponent in __instance.cusClothesSubCmp)
                            if (clothesComponent != null)
                            {
                                clothesComponent.useColorN01 = true;
                                clothesComponent.useColorN02 = true;
                                clothesComponent.useColorN03 = true;
                            }
                    }
                    // Reflect changed UseColors 
                    KoiClothesOverlayGui.RefreshMenuColors();
                }
            }

            public static Texture GetColormask(KoiClothesOverlayController controller, string clothesId)
            {
                if (GetKindIdsFromClothesId(clothesId, out int? part, out int? subPart))
                {
                    var listInfo = subPart == null ? controller.ChaControl.infoClothes[(int)part] : controller.ChaControl.infoParts[(int)subPart];
                    var manifest = listInfo.GetInfo(ChaListDefine.KeyType.MainManifest);

                    var mainAb = listInfo.GetInfo(ChaListDefine.KeyType.MainAB);
                    var ab = listInfo.GetInfo(ChaListDefine.KeyType.ColorMaskAB);
                    var texString = listInfo.GetInfo(ChaListDefine.KeyType.ColorMaskTex);

                    if (texString == "0")
                    {
                        ab = listInfo.GetInfo(ChaListDefine.KeyType.ColorMask02AB);
                        texString = listInfo.GetInfo(ChaListDefine.KeyType.ColorMask02Tex);
                    }
                    if (texString == "0")
                    {
                        ab = listInfo.GetInfo(ChaListDefine.KeyType.ColorMask03AB);
                        texString = listInfo.GetInfo(ChaListDefine.KeyType.ColorMask03Tex);
                    }
                    ab = ab == "0" ? mainAb : ab;

                    return CommonLib.LoadAsset<Texture2D>(ab, texString, false, manifest);
                }
                throw new Exception($"Failed to get colormask with id:{clothesId}");
            }
            #endregion

            [HarmonyPrefix]
            [HarmonyPatch(typeof(CustomTextureCreate), nameof(CustomTextureCreate.SetTexture), new Type[] { typeof(int), typeof(Texture) })]
            public static bool CustomTextureCreateSetTexturePrefix(CustomTextureCreate __instance, int propertyID)
            {
                int color = -1;
                if (propertyID == ChaShader._PatternMask1)
                    color = 0;
                else if (propertyID == ChaShader._PatternMask2)
                    color = 1;
                else if (propertyID == ChaShader._PatternMask3)
                    color = 2;

                var controller = __instance.trfParent.GetComponent<KoiClothesOverlayController>();
                if (
                    controller == null
                    || !__instance.CreateInitEnd
                    || color < 0
                ) return true;

                int kind = -1;
                var main = true;

                for (int i = 0; i < controller.ChaControl.ctCreateClothes.GetLength(0); i++)
                    for (int j = 0; j < controller.ChaControl.ctCreateClothes.GetLength(1); j++)
                        if (controller.ChaControl.ctCreateClothes[i, j] == __instance)
                        {
                            kind = i;
                            goto End;
                        }

                for (int i = 0; i < controller.ChaControl.ctCreateClothesSub.GetLength(0); i++)
                {
                    for (int j = 0; j < controller.ChaControl.ctCreateClothesSub.GetLength(1); j++)
                        if (controller.ChaControl.ctCreateClothesSub[i, j] == __instance)
                        {
                            kind = 0;
                            main = false;
                            goto End;
                        }
                }
                End:
                if (kind < 0) return true;

                var clothesId = GetClothesIdFromKind(main, kind);
                clothesId = MakePatternId(clothesId, color);

                var tex = controller.GetOverlayTex(clothesId, false)?.Texture ?? GetPatternPlaceholder();
                if (tex != null && controller.ChaControl.nowCoordinate.clothes.parts[kind].colorInfo[color].pattern == CustomPatternID)
                {
                    __instance.matCreate.SetTexture(propertyID, tex);
                    return false;
                }

                return true;
            }

            public static Texture GetPattern(KoiClothesOverlayController controller, string clothesId)
            {
                GetKindIdsFromClothesId(clothesId, out int? kindId, out int? subKindId);
                var color = GetColorFromPattern(clothesId);
                if (kindId != null && color >= 0)
                {
                    if (controller.ChaControl.nowCoordinate.clothes.parts[(int)kindId].colorInfo[color].pattern == CustomPatternID)
                        return GetPatternPlaceholder();

                    var pattern = controller.ChaControl.nowCoordinate.clothes.parts[(int)kindId].colorInfo[color].pattern;
                    var listInfo = controller.ChaControl.lstCtrl.GetListInfo(ChaListDefine.CategoryNo.mt_pattern, pattern);
                    if (listInfo != null)
                    {
                        string bundle = listInfo.GetInfo(ChaListDefine.KeyType.MainTexAB);
                        string asset = listInfo.GetInfo(ChaListDefine.KeyType.MainTex);

                        if ("0" != bundle && "0" != asset)
                            return CommonLib.LoadAsset<Texture2D>(bundle, asset);
                        else if (pattern == 0) return null;
                    }
                }
                throw new Exception($"Failed to get pattern with id:{clothesId}");
            }

#if KK || KKS
            /// <summary>
            /// Handle copying clothes between coordinates
            /// </summary>
            [HarmonyPostfix, HarmonyPatch(typeof(CvsClothesCopy), "CopyClothes")]
            private static void CopyClothesPostfix(TMP_Dropdown[] ___ddCoordeType, Toggle[] ___tglKind, Toggle[] ___tglSubKind)
            {
                var controller = MakerAPI.GetCharacterControl().GetComponent<KoiClothesOverlayController>();
                if (controller == null) return;

                // MainClothesNames is the same as ChaFileDefine.ClothesKind so index lines up
                var copySlots = KoiClothesOverlayMgr.MainClothesNames.Where((x, i) => ___tglKind[i].isOn).ToList();

                // Top clothes are on
                if (___tglKind[0].isOn)
                {
                    // Copy body/bra masks
                    copySlots.AddRange(Enum.GetNames(typeof(MaskKind)));

                    // Check which sub parts of top should be copied
                    // SubClothesNames is the same as ChaFileDefine.ClothesSubKind so index lines up
                    // bug? These toggles don't seem to be doing anything in the game, if top is selected then everything is always copied regardless of these toggles
                    // copySlots.AddRange(KoiClothesOverlayMgr.SubClothesNames.Where((x, i) => ___tglSubKind[i].isOn));
                    copySlots.AddRange(KoiClothesOverlayMgr.SubClothesNames);
                }

                var copySource = (ChaFileDefine.CoordinateType)___ddCoordeType[1].value;
                var copyDestination = (ChaFileDefine.CoordinateType)___ddCoordeType[0].value;

                var sourceDic = controller.GetOverlayTextures(copySource);
                var destinationDic = controller.GetOverlayTextures(copyDestination);

                foreach (var copySlot in copySlots)
                {
                    destinationDic.Remove(copySlot);
                    foreach (var data in sourceDic.Where(x => GetRealId(x.Key) == copySlot))
                        destinationDic[data.Key] = data.Value;
                }

                if (copyDestination == controller.CurrentCoordinate.Value)
                    controller.RefreshAllTextures();
            }
#endif

            [HarmonyPostfix]
            [HarmonyPatch(typeof(ChaListControl), nameof(ChaListControl.GetCategoryInfo))]
            //Inject a custom pattern you need to select to make custom patterns work
            private static void GetCategoryInfoPostHook(ref Dictionary<int, ListInfoBase> __result, ChaListDefine.CategoryNo type)
            {
                if (type != ChaListDefine.CategoryNo.mt_pattern) return;

                var listInfo = new ListInfoBase();
                listInfo.Set(
                    (int)type,
                    0,
                    new List<string>() { ChaListDefine.KeyType.Name.ToString(), ChaListDefine.KeyType.ID.ToString() },
                    new List<string>() { "Custom Overlay Pattern", CustomPatternID.ToString() });
                __result.Add(CustomPatternID, listInfo);
                // Ensure the None pattern is first, followed by our overlay pattern. Then just sort like normal
                __result = __result
                    .OrderBy(x => x.Key != 0)
                    .ThenBy(x => x.Key != CustomPatternID)
                    .ToDictionary(x => x.Key, x => x.Value);
            }
        }
    }
}
