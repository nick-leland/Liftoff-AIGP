using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Liftoff.TrackBuilder;
using UnityEngine;

namespace AigpGateMod
{
    /// <summary>
    /// Turns an "AIGP Gate" item (see CatalogInjection - it's built on the
    /// stock Air Gate's prefab) into the AIGP-spec gate whenever its skin
    /// gets applied. Only touches the per-instance objects of a placed gate.
    /// </summary>
    [HarmonyPatch(typeof(TrackItemSkinApplierAirGate), nameof(TrackItemSkinApplierAirGate.Apply))]
    internal static class StockGateResizePatch
    {
        private const float OuterMeters = 2.7f;
        private const float InnerOpeningMeters = 1.5f;
        // Must match AigpGateBuilder.DepthM.
        private const float FrameDepthMeters = 0.14f;
        private const float TriggerDepthMeters = 0.6f;
        // The game drops an item with its origin on the ground (the arch's
        // feet). Lift the gate by half its height so its bottom edge sits
        // there instead of its center.
        private const float LiftMeters = OuterMeters / 2f;

        private static readonly HashSet<int> AlreadyHandled = new();
        private static readonly Dictionary<string, Mesh> MeshCache = new();

        private static void Postfix(TrackItemSkinApplierAirGate __instance)
        {
            // Stock Air Gates stay stock; only our injected item converts.
            if (!AlreadyHandled.Contains(__instance.GetInstanceID()) && CatalogInjection.IsAigpGate(__instance))
                Convert(__instance);
        }

        internal static void Convert(TrackItemSkinApplierAirGate applier)
        {
            try
            {
                int id = applier.GetInstanceID();
                if (AlreadyHandled.Contains(id)) return;

                var field = typeof(TrackItemSkinApplierAirGate).GetField("targetMeshRenderers", BindingFlags.NonPublic | BindingFlags.Instance);
                var renderers = field?.GetValue(applier) as MeshRenderer[];
                if (renderers == null || renderers.Length == 0)
                {
                    Plugin.Log.LogWarning("[stock-gate] No targetMeshRenderers found on Air Gate skin applier.");
                    return;
                }

                // __instance.transform isn't necessarily an ancestor of the
                // renderers it targets - use their lowest common ancestor
                // (the "GateFabricArch...(Clone)" object, which also carries
                // the gate's own solid MeshCollider).
                Transform root = FindCommonAncestor(renderers) ?? applier.transform;

                // The root is deliberately NOT rescaled. Everything we add is
                // sized in true meters (dividing out whatever scale the root
                // already has), so a scale factor bought nothing - and the
                // old world-space measurement it relied on changed with the
                // gate's rotation (logged 2.03-2.56m for the same gate).
                Vector3 rootScale = Abs(root.lossyScale);

                foreach (var r in renderers) r.enabled = false;

                Vector3 centerLocal = new Vector3(0f, LiftMeters / rootScale.y, 0f);
                AttachVisual(root, rootScale, centerLocal);
                ReplaceSolidCollision(root, rootScale);
                ReplaceCheckpoint(root, root.TransformPoint(centerLocal));

                AlreadyHandled.Add(id);
                Plugin.Log.LogInfo($"[stock-gate] '{root.name}' converted to AIGP gate (root scale {rootScale}).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[stock-gate] Conversion failed: {ex}");
            }
        }

        /// <summary>
        /// Our prefab is authored at true 2.7m size; cancel the root's own
        /// scale so it always comes out at 2.7m. Its beam colliders are
        /// removed: the root's own (reshaped) collider is the one that both
        /// physics and the Track Editor's click-to-select use.
        /// </summary>
        private static void AttachVisual(Transform root, Vector3 rootScale, Vector3 centerLocal)
        {
            if (Plugin.GatePrefab == null)
            {
                Plugin.Log.LogWarning("[stock-gate] GatePrefab not loaded; stock mesh hidden but no replacement visual spawned.");
                return;
            }

            GameObject visual = UnityEngine.Object.Instantiate(Plugin.GatePrefab, root);
            visual.name = "AigpGateVisual";
            visual.transform.localPosition = centerLocal;
            visual.transform.localRotation = Quaternion.identity;
            visual.transform.localScale = Divide(Vector3.one, rootScale);

            // Disabled as well as destroyed: Destroy only happens at the
            // end of the frame, and they must not count as stock colliders.
            foreach (var c in visual.GetComponentsInChildren<Collider>(true))
            {
                c.enabled = false;
                UnityEngine.Object.Destroy(c);
            }
        }

        /// <summary>
        /// The stock arch's solid colliders were still active after we hid
        /// its mesh - invisible walls in the arch's shape, not our frame's.
        /// The Track Editor picks items by raycasting against colliders, so
        /// rather than removing the gate's own MeshCollider (which would
        /// leave nothing to click), reshape it into our square frame and
        /// turn off every other solid stock collider.
        /// </summary>
        private static void ReplaceSolidCollision(Transform root, Vector3 rootScale)
        {
            var rootCollider = root.GetComponent<MeshCollider>();
            if (rootCollider == null)
            {
                rootCollider = root.gameObject.AddComponent<MeshCollider>();
                Plugin.Log.LogWarning("[stock-gate] Gate root had no MeshCollider; added one for the frame.");
            }
            rootCollider.convex = false;
            rootCollider.isTrigger = false;
            rootCollider.sharedMesh = GetFrameMesh(rootScale);

            int disabled = 0;
            foreach (var c in root.GetComponentsInChildren<Collider>(true))
            {
                if (c == rootCollider || c.isTrigger || !c.enabled) continue;
                c.enabled = false;
                disabled++;
            }
            Plugin.Log.LogInfo($"[stock-gate] Root collider reshaped to the AIGP frame; disabled {disabled} other stock solid collider(s).");
        }

        /// <summary>
        /// "Checkpoint" holds the gate-pass trigger (an arch-shaped convex
        /// MeshCollider) and the translucent blue "next gate" highlight
        /// (a MeshRenderer with the same arch mesh). Swap both to the 1.5m
        /// square opening, centered on the gate's opening (gateCenterWorld).
        /// RaceCheckpoint.visualizerTargetOffset (where the flight reticle
        /// aims, in Checkpoint-local space; stock (0, 0.70, 0) for the arch)
        /// gets the same center.
        /// </summary>
        private static void ReplaceCheckpoint(Transform root, Vector3 gateCenterWorld)
        {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t.name != "Checkpoint") continue;

                // Through-axis = the arch opening collider's thinnest axis.
                int depthAxis = 2;
                var meshCollider = t.GetComponent<MeshCollider>();
                if (meshCollider != null && meshCollider.sharedMesh != null)
                {
                    Vector3 s = meshCollider.sharedMesh.bounds.size;
                    if (s.x <= s.y && s.x <= s.z) depthAxis = 0;
                    else if (s.y <= s.x && s.y <= s.z) depthAxis = 1;
                    UnityEngine.Object.Destroy(meshCollider);
                }

                Vector3 scale = Abs(t.lossyScale);
                Vector3 worldSize = depthAxis switch
                {
                    0 => new Vector3(TriggerDepthMeters, InnerOpeningMeters, InnerOpeningMeters),
                    1 => new Vector3(InnerOpeningMeters, TriggerDepthMeters, InnerOpeningMeters),
                    _ => new Vector3(InnerOpeningMeters, InnerOpeningMeters, TriggerDepthMeters),
                };
                Vector3 localSize = Divide(worldSize, scale);
                Vector3 localCenter = t.InverseTransformPoint(gateCenterWorld);

                var box = t.gameObject.AddComponent<BoxCollider>();
                box.isTrigger = true;
                box.center = localCenter;
                box.size = localSize;

                // The highlight renderer must stay: deleting it broke
                // selecting placed gates, and a runtime transparent material
                // rendered opaque grey (that shader variant isn't in the
                // game build). Keep its own material, give it a square mesh.
                var filter = t.GetComponent<MeshFilter>();
                if (filter != null) filter.sharedMesh = GetSquareQuad(localSize, depthAxis, localCenter);

                foreach (var comp in t.GetComponents<Component>())
                {
                    if (comp == null || comp.GetType().Name != "RaceCheckpoint") continue;
                    comp.GetType()
                        .GetField("visualizerTargetOffset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.SetValue(comp, localCenter);
                }
            }
        }

        /// <summary>
        /// Four boxes forming the 2.7m/1.5m/0.14m frame in the XY plane (same
        /// layout as AigpGateBuilder), lifted by LiftMeters so it matches the
        /// visual, expressed in a parent space scaled by `scale`.
        /// </summary>
        private static Mesh GetFrameMesh(Vector3 scale)
        {
            string key = $"frame:{scale.x:F4},{scale.y:F4},{scale.z:F4}";
            if (MeshCache.TryGetValue(key, out var cached) && cached != null) return cached;

            float half = OuterMeters / 2f, innerHalf = InnerOpeningMeters / 2f;
            float mid = (innerHalf + half) / 2f, border = half - innerHalf, y = LiftMeters;
            var boxes = new (Vector3 center, Vector3 size)[]
            {
                (new Vector3(0f, y + mid, 0f), new Vector3(OuterMeters, border, FrameDepthMeters)),
                (new Vector3(0f, y - mid, 0f), new Vector3(OuterMeters, border, FrameDepthMeters)),
                (new Vector3(-mid, y, 0f), new Vector3(border, InnerOpeningMeters, FrameDepthMeters)),
                (new Vector3(mid, y, 0f), new Vector3(border, InnerOpeningMeters, FrameDepthMeters)),
            };

            var verts = new List<Vector3>();
            var tris = new List<int>();
            // Outward-facing quads of a unit cube, as corner indices (bit0=x, bit1=y, bit2=z).
            int[][] faces =
            {
                new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, // -z, +z
                new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 }, // -y, +y
                new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 }, // -x, +x
            };
            foreach (var (center, size) in boxes)
            {
                int start = verts.Count;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? -0.5f : 0.5f, (i & 2) == 0 ? -0.5f : 0.5f, (i & 4) == 0 ? -0.5f : 0.5f);
                    verts.Add(Divide(center + Vector3.Scale(corner, size), scale));
                }
                foreach (var f in faces)
                {
                    tris.Add(start + f[0]); tris.Add(start + f[1]); tris.Add(start + f[2]);
                    tris.Add(start + f[0]); tris.Add(start + f[2]); tris.Add(start + f[3]);
                }
            }

            var mesh = new Mesh { name = "AigpFrameCollider" };
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            MeshCache[key] = mesh;
            return mesh;
        }

        /// <summary>
        /// A flat, double-sided rectangle centered on `center`, spanning
        /// localSize on the two axes other than depthAxis.
        /// </summary>
        private static Mesh GetSquareQuad(Vector3 localSize, int depthAxis, Vector3 center)
        {
            string key = $"quad:{depthAxis}:{localSize.x:F4},{localSize.y:F4},{localSize.z:F4}@{center.x:F4},{center.y:F4},{center.z:F4}";
            if (MeshCache.TryGetValue(key, out var cached) && cached != null) return cached;

            Vector3 h = localSize / 2f;
            Vector3 P(float a, float b) => center + depthAxis switch
            {
                0 => new Vector3(0f, a * h.y, b * h.z),
                1 => new Vector3(a * h.x, 0f, b * h.z),
                _ => new Vector3(a * h.x, b * h.y, 0f),
            };
            // Cross product of P's two in-plane axes (X*Z = -Y for depthAxis 1).
            Vector3 n = depthAxis switch { 0 => Vector3.right, 1 => Vector3.down, _ => Vector3.forward };

            // Separate vertices per side so each side gets its own normal
            // (shared vertices + both windings would average to zero).
            Vector3[] c = { P(-1, -1), P(1, -1), P(1, 1), P(-1, 1) };
            Vector2[] uv = { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
            var mesh = new Mesh { name = "AigpCheckpointSquare" };
            mesh.vertices = new[] { c[0], c[1], c[2], c[3], c[0], c[1], c[2], c[3] };
            mesh.uv = new[] { uv[0], uv[1], uv[2], uv[3], uv[0], uv[1], uv[2], uv[3] };
            mesh.normals = new[] { n, n, n, n, -n, -n, -n, -n };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7 };
            mesh.RecalculateBounds();
            MeshCache[key] = mesh;
            return mesh;
        }

        private static Vector3 Abs(Vector3 v) => new Vector3(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        private static Vector3 Divide(Vector3 a, Vector3 b) => new Vector3(a.x / b.x, a.y / b.y, a.z / b.z);

        private static Transform FindCommonAncestor(MeshRenderer[] renderers)
        {
            Transform candidate = renderers[0].transform;
            while (candidate != null)
            {
                bool allUnder = true;
                foreach (var r in renderers)
                {
                    if (!r.transform.IsChildOf(candidate)) { allUnder = false; break; }
                }
                if (allUnder) return candidate;
                candidate = candidate.parent;
            }
            return null;
        }
    }
}
