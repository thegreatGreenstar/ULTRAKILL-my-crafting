// SPDX-License-Identifier: MIT
// The empty-arena sweep: while V1 drives, ULTRAKILL's own static level
// collision is disabled so only streamed Minecraft blocks collide.

using System.Collections.Generic;
using UKMC.Plugin.Core;
using UnityEngine;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>Marks a section GameObject as ours, so the sweep never disables it.</summary>
    internal sealed class UkmcSection : MonoBehaviour
    {
    }

    /// <summary>
    /// Disables ULTRAKILL's static level colliders while V1 drives, and puts
    /// them back when Steve does. Triggers, V1's own colliders, our streamed
    /// sections and moving actors are kept; see <see cref="ArenaCollider"/>.
    /// </summary>
    internal sealed class ArenaStripper
    {
        private readonly HashSet<Collider> disabled = new HashSet<Collider>();
        private readonly HashSet<Renderer> disabledRenderers = new HashSet<Renderer>();
        private bool active;
        private Rigidbody playerBody;
        private CollisionDetectionMode savedDetection;

        public bool Active
        {
            get { return this.active; }
        }

        public int DisabledCount
        {
            get { return this.disabled.Count; }
        }

        /// <summary>
        /// Follow V1 mode: sweep ULTRAKILL's static level collision as soon as
        /// V1 drives, and restore it when Steve does or a level loads. V1 may
        /// fall until the streamed Minecraft world catches it; that is the
        /// point of separating the two sides.
        /// </summary>
        public void Keep(bool v1Mode)
        {
            if (!v1Mode)
            {
                this.Stop();
                return;
            }

            if (!this.active)
            {
                this.active = true;
                this.Sweep();
            }
        }

        /// <summary>A level loaded: drop the old sweep and let Keep decide again.</summary>
        public void OnSceneLoaded()
        {
            this.Stop();
        }

        private void Stop()
        {
            if (!this.active)
            {
                return;
            }

            this.active = false;
            this.Restore();
        }

        private void Sweep()
        {
            NewMovement v1 = MonoSingleton<NewMovement>.Instance;
            // Our sections are thin mesh surfaces and a slam can pass V1
            // through them. Speculative CCD supports mesh colliders, plain
            // continuous does not.
            if (v1 != null && v1.rb != null)
            {
                this.playerBody = v1.rb;
                this.savedDetection = v1.rb.collisionDetectionMode;
                v1.rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            }

            int added = 0;
            foreach (Collider collider in Object.FindObjectsOfType<Collider>())
            {
                if (collider == null || !collider.enabled || this.disabled.Contains(collider))
                {
                    continue;
                }

                var arena = new ArenaCollider(
                    collider.isTrigger,
                    IsPlayer(collider, v1),
                    collider.GetComponent<UkmcSection>() != null,
                    IsActor(collider),
                    IsKillVolume(collider));
                if (arena.ShouldDisable)
                {
                    collider.enabled = false;
                    this.disabled.Add(collider);
                    // The static level's picture goes with its collision, so
                    // the V1 capture shows only Minecraft's blocks and
                    // ULTRAKILL's effects.
                    Renderer renderer = collider.GetComponentInParent<Renderer>();
                    if (renderer != null && renderer.enabled && this.disabledRenderers.Add(renderer))
                    {
                        renderer.enabled = false;
                    }

                    added++;
                }
            }

            UkmcPlugin.Log.LogInfo(
                "arena swept: " + added + " newly disabled, " + this.disabled.Count + " colliders, "
                + this.disabledRenderers.Count + " renderers, V1 "
                + (v1 != null ? "present" : "missing"));
        }

        private void Restore()
        {
            if (this.playerBody != null)
            {
                this.playerBody.collisionDetectionMode = this.savedDetection;
                this.playerBody = null;
            }

            int restored = 0;
            foreach (Collider collider in this.disabled)
            {
                if (collider != null)
                {
                    collider.enabled = true;
                    restored++;
                }
            }

            this.disabled.Clear();
            int restoredRenderers = 0;
            foreach (Renderer renderer in this.disabledRenderers)
            {
                if (renderer != null)
                {
                    renderer.enabled = true;
                    restoredRenderers++;
                }
            }

            this.disabledRenderers.Clear();
            UkmcPlugin.Log.LogInfo(
                "arena restored: " + restored + " colliders, " + restoredRenderers + " renderers");
        }

        private static bool IsPlayer(Collider collider, NewMovement v1)
        {
            if (v1 == null)
            {
                return false;
            }

            return collider == v1.playerCollider
                || collider.transform == v1.transform
                || collider.transform.IsChildOf(v1.transform);
        }

        private static bool IsActor(Collider collider)
        {
            return collider.attachedRigidbody != null
                || collider.GetComponentInParent<CharacterController>() != null;
        }

        private static bool IsKillVolume(Collider collider)
        {
            return collider.GetComponentInParent<DeathZone>() != null
                || collider.GetComponentInParent<OutOfBounds>() != null;
        }
    }
}
