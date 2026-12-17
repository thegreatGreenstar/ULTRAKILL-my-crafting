// SPDX-License-Identifier: MIT
// The Unity end of the block world: drains meshed sections into
// MeshColliders at a frame budget and keeps the objects in step with the link.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using UKMC.Plugin.Core;
using UKMC.Protocol;
using UnityEngine;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>Feeds the world messages from the link thread into the model.</summary>
    internal sealed class BlockWorldListener : LinkListener
    {
        private readonly BlockWorld world;

        public BlockWorldListener(BlockWorld world)
        {
            this.world = world;
        }

        public override void OnWorld(World world)
        {
            this.world.Open(world);
        }

        public override void OnWorldClose(WorldClose close)
        {
            this.world.Close(close);
        }

        public override void OnPlayer(Player player)
        {
            this.world.MovePlayer(player);
        }

        public override void OnBlockDef(BlockDef block)
        {
            this.world.Define(block);
        }

        public override void OnSection(byte[] payload)
        {
            this.world.AddSection(payload);
        }

        public override void OnSectionUnload(SectionUnload unload)
        {
            this.world.Unload(unload);
        }
    }

    /// <summary>
    /// Owns one GameObject and MeshCollider per section. Drain runs on the
    /// main thread from Plugin.Frame, meshes nearest-first inside a budget,
    /// and keeps the old collider in place until the new mesh is ready.
    /// </summary>
    internal sealed class UnityBlockWorld
    {
        /// <summary>ULTRAKILL's environment layer, the one V1 collides with.</summary>
        public const int EnvironmentLayer = 8;

        public const float FrameBudgetMs = 4f;

        private readonly BlockWorld world = new BlockWorld();
        private readonly BlockAnchor anchor = new BlockAnchor();
        private readonly Dictionary<SectionKey, SectionObject> objects =
            new Dictionary<SectionKey, SectionObject>();
        private uint shownWorld;
        private int placed;
        private float nextReport;

        public LinkListener Listener
        {
            get { return new BlockWorldListener(this.world); }
        }

        /// <summary>Main-thread work: apply removals, then mesh within budget.</summary>
        public void Drain()
        {
            uint id = this.world.WorldId;
            if (id != this.shownWorld)
            {
                this.shownWorld = id;
                this.Clear();
                this.anchor.Clear();
                this.placed = 0;
                if (id != 0)
                {
                    UkmcPlugin.Log.LogInfo("block world " + id + ": streaming sections");
                }
            }

            foreach (SectionKey key in this.world.TakeRemoved())
            {
                this.Destroy(key);
            }

            if (!this.anchor.IsSet || this.world.TakeAnchorReset())
            {
                this.anchor.Clear();
                this.TryAnchor();
            }

            if (this.anchor.IsSet)
            {
                var watch = Stopwatch.StartNew();
                SectionKey section;
                SectionMesh mesh;
                while (watch.Elapsed.TotalMilliseconds < FrameBudgetMs
                    && this.world.TryTakeNearest(out section, out mesh))
                {
                    this.Apply(section, mesh);
                    this.placed++;
                }
            }

            if (Time.realtimeSinceStartup >= this.nextReport)
            {
                this.nextReport = Time.realtimeSinceStartup + 5f;
                UkmcPlugin.Log.LogInfo(
                    "block world " + id + ": " + this.placed + " sections placed, "
                    + this.objects.Count + " live, anchor "
                    + (this.anchor.IsSet ? "set" : "unset")
                    + ", player " + (this.world.PlayerPos != null ? "pos" : "none")
                    + ", v1 " + (MonoSingleton<NewMovement>.Instance != null ? "ok" : "none")
                    + ", timeScale " + Time.timeScale
                    + ", scene " + SceneHelper.CurrentScene);
            }
        }

        /// <summary>
        /// The test mode where Minecraft owns the view: V1's camera and body
        /// follow the player's yaw and pitch instead of the reverse, so the mod
        /// stops cancelling Minecraft's turn and stops mirroring V1's pose.
        /// </summary>
        public void FollowMinecraftCamera(bool enabled)
        {
            if (!enabled)
            {
                return;
            }

            float[] rot = this.world.PlayerRot;
            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            CameraController camera = MonoSingleton<CameraController>.Instance;
            if (rot == null || rot.Length < 2 || v1 == null || camera == null || camera.cam == null)
            {
                return;
            }

            camera.cam.transform.rotation = Quaternion.Euler(rot[1], rot[0], 0f);
            v1.transform.rotation = Quaternion.Euler(0f, rot[0], 0f);
        }

        /// <summary>
        /// Pair the latest wire player position with V1's Unity feet. Skipped
        /// in menus, where the pose is not the one the player will drive.
        /// </summary>
        private void TryAnchor()
        {
            double[] player = this.world.PlayerPos;
            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            if (player == null || player.Length < 3 || v1 == null)
            {
                return;
            }

            string scene = SceneHelper.CurrentScene;
            if (Time.timeScale <= 0f
                || string.IsNullOrEmpty(scene)
                || scene.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return;
            }

            Transform t = v1.transform;
            // The sandbox and menus can lack the collider; the transform
            // height is then the best feet estimate, as in the snapshot.
            float feetY = v1.playerCollider != null
                ? v1.playerCollider.bounds.min.y
                : t.position.y;
            this.anchor.Set(
                this.world.WorldId,
                player,
                new[] { t.position.x, feetY, t.position.z });
        }

        private void Apply(SectionKey key, SectionMesh mesh)
        {
            if (mesh == null || mesh.TriangleCount == 0)
            {
                this.Destroy(key);
                return;
            }

            SectionObject entry;
            if (!this.objects.TryGetValue(key, out entry))
            {
                var go = new GameObject("ukmc-section " + key);
                go.layer = EnvironmentLayer;
                MeshCollider collider = go.AddComponent<MeshCollider>();
                collider.convex = false;
                var unity = new Mesh { name = go.name };
                entry = new SectionObject(go, collider, unity);
                this.objects.Add(key, entry);
            }

            float x, y, z;
            this.anchor.Map(
                key.X * SectionMesher.Side,
                key.Y * SectionMesher.Side,
                key.Z * SectionMesher.Side,
                out x, out y, out z);
            entry.Go.transform.position = new Vector3(x, y, z);

            entry.Mesh.Clear();
            var vertices = new Vector3[mesh.Vertices.Count / 3];
            for (int i = 0; i < vertices.Length; i++)
            {
                // Minecraft x grows opposite to Unity x, so each section is
                // mirrored around its own origin.
                vertices[i] = new Vector3(
                    -mesh.Vertices[i * 3] * BlockAnchor.UnitsPerBlock,
                    mesh.Vertices[i * 3 + 1] * BlockAnchor.UnitsPerBlock,
                    mesh.Vertices[i * 3 + 2] * BlockAnchor.UnitsPerBlock);
            }

            var triangles = new int[mesh.Triangles.Count];
            for (int t = 0; t + 2 < mesh.Triangles.Count; t += 3)
            {
                // Mirroring reverses winding. Swapping two corners keeps front
                // faces outward, which raycasts against the collider need.
                triangles[t] = mesh.Triangles[t];
                triangles[t + 1] = mesh.Triangles[t + 2];
                triangles[t + 2] = mesh.Triangles[t + 1];
            }

            entry.Mesh.vertices = vertices;
            entry.Mesh.triangles = triangles;
            entry.Mesh.RecalculateBounds();

            // Unity does not recook a collider when the mesh instance is the
            // same, so clear it first to force the update.
            entry.Collider.sharedMesh = null;
            entry.Collider.sharedMesh = entry.Mesh;
        }

        private void Destroy(SectionKey key)
        {
            SectionObject entry;
            if (this.objects.TryGetValue(key, out entry))
            {
                UnityEngine.Object.Destroy(entry.Go);
                UnityEngine.Object.Destroy(entry.Mesh);
                this.objects.Remove(key);
            }
        }

        private void Clear()
        {
            var keys = new List<SectionKey>(this.objects.Keys);
            foreach (SectionKey key in keys)
            {
                this.Destroy(key);
            }
        }

        private sealed class SectionObject
        {
            public SectionObject(GameObject go, MeshCollider collider, Mesh mesh)
            {
                this.Go = go;
                this.Collider = collider;
                this.Mesh = mesh;
            }

            public GameObject Go { get; }

            public MeshCollider Collider { get; }

            public Mesh Mesh { get; }
        }
    }
}
