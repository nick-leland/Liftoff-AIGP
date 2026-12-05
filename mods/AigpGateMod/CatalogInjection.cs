using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Liftoff.TrackBuilder;
using Liftoff.TrackBuilder.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace AigpGateMod
{
    /// <summary>
    /// Adds "AIGP Gate" to the Track Editor as its own item.
    ///
    /// The game keeps every placeable item's TrackItemInfo in one catalog
    /// object (obfuscated class; loads them all through Addressables, then
    /// everything - picker buttons, skin registry, track loading by itemID -
    /// reads that one list). We append a copy of the stock Air Gate's entry
    /// with our own itemID right as that list is constructed, so the game
    /// never sees a catalog without it. The copy still points at the Air
    /// Gate's own prefab, which loads through Addressables normally - unlike
    /// the earlier attempts, which needed a custom loader and/or injected
    /// into the picker after the fact, and broke the loading screen.
    ///
    /// Placed instances record our itemID in their blueprint; StockGateResize
    /// converts only those, so the stock Air Gate keeps working as before.
    /// </summary>
    internal static class CatalogInjection
    {
        internal const string AigpItemId = "AigpGate270x270cm01";
        private const string StockAirGateItemId = "GateFabricArch210x150cm01";

        /// <summary>Abstract base MonoBehaviour of every track item (obfuscated name).</summary>
        internal static Type TrackItemBaseType;
        private static FieldInfo _blueprintField;
        private static FieldInfo _catalogListField;
        private static TrackItemInfo _aigpInfo;

        internal static void Apply(Harmony harmony)
        {
            Assembly game = typeof(TrackItemInfo).Assembly;
            Type[] types;
            try { types = game.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

            // TrackItem<T> is readable; its parent is the obfuscated base that
            // holds the blueprint. (Searching by an abstract GetDefaultBlueprint
            // instead matched the HUD editor's unrelated item base first.)
            TrackItemBaseType = typeof(TrackItem<>).BaseType;
            _blueprintField = TrackItemBaseType?
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .FirstOrDefault(f => f.FieldType == typeof(TrackBlueprint));
            if (TrackItemBaseType == null || _blueprintField == null)
            {
                Plugin.Log.LogError("[catalog] Couldn't find the track item base type / its blueprint field - AIGP Gate item not added.");
                return;
            }

            // Catalog: has a List<TrackItemInfo> and a const "TrackItemInfo" (its Addressables label).
            Type catalogType = types.FirstOrDefault(t =>
                t.GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Any(f => f.FieldType == typeof(List<TrackItemInfo>)) &&
                t.GetFields(BindingFlags.Public | BindingFlags.Static).Any(f => f.IsLiteral && (f.GetRawConstantValue() as string) == "TrackItemInfo"));
            _catalogListField = catalogType?
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(f => f.FieldType == typeof(List<TrackItemInfo>));
            ConstructorInfo catalogCtor = catalogType?
                .GetConstructors(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(IEnumerable<TrackItemInfo>));
            if (catalogCtor == null || _catalogListField == null)
            {
                Plugin.Log.LogError("[catalog] Couldn't find the item catalog - AIGP Gate item not added.");
                return;
            }
            harmony.Patch(catalogCtor, postfix: new HarmonyMethod(typeof(CatalogInjection), nameof(CatalogPostfix)));

            // Picker drag-previews have no blueprint, and when no skin was
            // picked the game never applies one, so the skin-apply hook never
            // sees them. Convert them from the "apply skin to item X" call
            // instead, which runs either way and carries the itemID.
            // (Non-generic overload only; the generic one is used for real
            // placements, which have a blueprint and always get a skin.)
            Type actionOfItem = typeof(Action<>).MakeGenericType(TrackItemBaseType);
            var previewSkinMethods = types
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(m => !m.IsGenericMethodDefinition && !m.IsAbstract && m.ReturnType == typeof(void))
                .Where(m =>
                {
                    var p = m.GetParameters();
                    return p.Length == 4 && p[0].ParameterType == TrackItemBaseType && p[1].ParameterType == typeof(string)
                        && p[2].ParameterType == typeof(string) && p[3].ParameterType == actionOfItem;
                })
                .ToList();
            foreach (var m in previewSkinMethods)
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(CatalogInjection), nameof(PreviewSkinPrefix)));

            Plugin.Log.LogInfo($"[catalog] Hooked item catalog and {previewSkinMethods.Count} preview skin method(s).");
        }

        private static void CatalogPostfix(object __instance)
        {
            try
            {
                var list = (List<TrackItemInfo>)_catalogListField.GetValue(__instance);
                if (list == null || list.Any(i => i != null && i.ItemId == AigpItemId)) return;

                if (_aigpInfo == null)
                {
                    TrackItemInfo airGate = list.FirstOrDefault(i => i != null && i.ItemId == StockAirGateItemId);
                    if (airGate == null)
                    {
                        Plugin.Log.LogError($"[catalog] Stock Air Gate ('{StockAirGateItemId}') not in catalog - AIGP Gate item not added.");
                        return;
                    }
                    _aigpInfo = UnityEngine.Object.Instantiate(airGate);
                    AccessTools.Field(typeof(TrackItemInfo), "itemId").SetValue(_aigpInfo, AigpItemId);
                    // Only the default skin: the Air Gate's 7 colour skins
                    // would all be hidden under our visual anyway.
                    AccessTools.Field(typeof(TrackItemInfo), "skinReferences")
                        .SetValue(_aigpInfo, new[] { airGate.DefaultSkinReference });
                    _aigpInfo.name = AigpItemId;
                    _aigpInfo.hideFlags = HideFlags.DontUnloadUnusedAsset;
                }

                list.Add(_aigpInfo);
                Plugin.Log.LogInfo($"[catalog] Added '{AigpItemId}' to the item catalog ({list.Count} items).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[catalog] Failed to add AIGP Gate item: {ex}");
            }
        }

        private static void PreviewSkinPrefix(Component __0, string __1)
        {
            if (__0 == null || __1 != AigpItemId) return;
            var applier = __0.GetComponentInChildren<TrackItemSkinApplierAirGate>(true);
            if (applier != null) StockGateResizePatch.Convert(applier);
        }

        /// <summary>True if this skin applier belongs to an AIGP Gate item (not a stock Air Gate).</summary>
        internal static bool IsAigpGate(Component skinApplier)
        {
            if (TrackItemBaseType == null) return false;
            for (Transform t = skinApplier.transform; t != null; t = t.parent)
            {
                Component item = t.GetComponent(TrackItemBaseType);
                if (item != null)
                    return (_blueprintField.GetValue(item) as TrackBlueprint)?.itemID == AigpItemId;
            }
            return false;
        }
    }

    /// <summary>
    /// The selected item's header in the properties panel (icon, skin name,
    /// skin count). It shows the skin's name, so our item would read
    /// "Liftoff Light"; show our own name and icon instead.
    /// </summary>
    [HarmonyPatch(typeof(TrackBuilderSkinSelectButton))]
    internal static class SkinHeaderPatch
    {
        private const string DisplayName = "AIGP Gate";
        private static readonly HashSet<int> ShowingAigp = new();

        [HarmonyPrefix, HarmonyPatch("SetData")]
        private static void SetDataPrefix(TrackBuilderSkinSelectButton __instance, string trackItemId)
        {
            if (trackItemId == CatalogInjection.AigpItemId) ShowingAigp.Add(__instance.GetInstanceID());
            else ShowingAigp.Remove(__instance.GetInstanceID());
        }

        [HarmonyPrefix, HarmonyPatch("SetSelectedSkin")]
        private static bool SetSelectedSkinPrefix(TrackBuilderSkinSelectButton __instance, Image ___icon, TMP_Text ___skinName)
        {
            if (!ShowingAigp.Contains(__instance.GetInstanceID())) return true;
            if (Plugin.IconSprite != null)
            {
                ___icon.enabled = true;
                ___icon.sprite = Plugin.IconSprite;
            }
            ___skinName.text = DisplayName;
            return false;
        }
    }

    /// <summary>Our item reuses the Air Gate's icon reference; show our own icon instead.</summary>
    [HarmonyPatch(typeof(TrackItemCreateButton), "LoadIcon")]
    internal static class CreateButtonIconPatch
    {
        private static bool Prefix(TrackItemInfo ___info, Image ___iconRenderer)
        {
            if (___info == null || ___info.ItemId != CatalogInjection.AigpItemId || Plugin.IconSprite == null) return true;
            ___iconRenderer.sprite = Plugin.IconSprite;
            return false;
        }
    }
}
