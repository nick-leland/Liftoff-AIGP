using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace AigpGateMod
{
    /// <summary>
    /// Unofficial Liftoff mod: adds an "AIGP Gate" Track Editor item matching
    /// the AI Grand Prix Virtual Qualifier spec (VADR-TS-002): 2700x2700mm
    /// frame with a 1500x1500mm opening. See CatalogInjection.cs (the item)
    /// and StockGateResize.cs (turning its Air Gate base into the AIGP gate).
    /// F8 also spawns a standalone (visual + collision only, not a race
    /// checkpoint) copy in front of the camera.
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.nicholasleland.aigpgatemod";
        public const string Name = "AIGP Gate Mod";
        public const string Version = "0.5.0";

        internal static ManualLogSource Log;
        internal static GameObject GatePrefab;
        internal static Sprite IconSprite;

        private void Awake()
        {
            Log = Logger;

            string pluginDir = Path.GetDirectoryName(Info.Location);
            string bundlePath = Path.Combine(pluginDir, "aigpgate");

            if (!File.Exists(bundlePath))
            {
                Log.LogError($"AssetBundle not found at {bundlePath}. The mod will not function.");
                return;
            }

            AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
            if (bundle == null)
            {
                Log.LogError("Failed to load aigpgate AssetBundle.");
                return;
            }

            GatePrefab = bundle.LoadAsset<GameObject>("AigpGate");
            if (GatePrefab == null)
            {
                Log.LogError("AssetBundle loaded but AigpGate prefab was not found inside it.");
                return;
            }
            DontDestroyOnLoad(GatePrefab);

            IconSprite = bundle.LoadAsset<Sprite>("aigp_gate_icon");
            if (IconSprite == null)
            {
                var subs = bundle.LoadAssetWithSubAssets<Sprite>("aigp_gate_icon");
                if (subs != null && subs.Length > 0) IconSprite = subs[0];
            }
            if (IconSprite == null) Log.LogWarning("Picker icon not found in AssetBundle; AIGP Gate will show the Air Gate icon.");

            var harmony = new Harmony(Guid);
            harmony.PatchAll(Assembly.GetExecutingAssembly());
            CatalogInjection.Apply(harmony);
            Log.LogInfo("AIGP gate asset loaded and patches applied.");
        }
    }

    /// <summary>
    /// Liftoff destroys BepInEx's own GameObject during early boot, so no
    /// MonoBehaviour of ours survives to run Update(). Instead, piggyback on
    /// Time.deltaTime's getter, which the game reads every frame regardless.
    /// </summary>
    [HarmonyPatch(typeof(Time), nameof(Time.deltaTime), MethodType.Getter)]
    internal static class FrameTickPatch
    {
        private static int _lastFrame = -1;
        private static int _spawnCount;
        private const KeyCode SpawnKey = KeyCode.F8;

        private static void Postfix()
        {
            int frame = Time.frameCount;
            if (frame == _lastFrame) return; // deltaTime is read many times per frame
            _lastFrame = frame;

            if (!Input.GetKeyDown(SpawnKey) || Plugin.GatePrefab == null) return;

            Camera cam = Camera.main;
            if (cam == null)
            {
                foreach (var c in Object.FindObjectsOfType<Camera>())
                {
                    if (c.isActiveAndEnabled) { cam = c; break; }
                }
            }
            if (cam == null)
            {
                Plugin.Log.LogWarning("No camera found; cannot determine spawn position.");
                return;
            }

            Vector3 position = cam.transform.position + cam.transform.forward * 3f;
            // The branded (textured) face is the gate's local +Z side; point
            // it back toward the camera.
            Quaternion rotation = Quaternion.LookRotation(-cam.transform.forward, Vector3.up);

            GameObject instance = Object.Instantiate(Plugin.GatePrefab, position, rotation);
            instance.name = "AigpGate (spawned)";
            _spawnCount++;
            Plugin.Log.LogInfo($"Spawned AIGP gate #{_spawnCount} at {position} using camera '{cam.name}'.");
        }
    }
}
