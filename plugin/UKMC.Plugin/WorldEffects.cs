// SPDX-License-Identifier: MIT
// Collects ULTRAKILL's world objects for the Minecraft mirror.

using System;
using System.Collections.Generic;
using HarmonyLib;
using UKMC.Protocol;
using UnityEngine;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Scans the ULTRAKILL objects that should appear in Minecraft's world and
    /// converts their transforms through the block anchor.
    ///
    /// ULTRAKILL stays authoritative: its projectiles already move and collide
    /// against the streamed Minecraft section colliders, so a nail impales a
    /// Minecraft wall there. This only reports where each object ended up, in
    /// Minecraft blocks, plus its velocity so the mod can extrapolate between
    /// snapshots. Stuck objects are flagged so the mod holds them exactly.
    /// </summary>
    internal static class WorldEffects
    {
        /// <summary>Matches the wire's per-message cap.</summary>
        internal const int MaxEffects = 4096;

        private const int PerType = 2048;

        /// <summary>A player-owned hard share; enemies take what is left.</summary>
        private const int PlayerBudget = 2048;
        private const float StuckSpeedSq = 0.04f;

        // The ULTRAKILL components worth mirroring. They are all MonoBehaviours
        // on individual objects; ULTRAKILL has no common projectile base class.
        // The Minotaur's poison cloud is handled separately: it is not a
        // component but the Minotaur's toxicCloud GameObjects.
        private static readonly Type[] Tracked =
        {
            typeof(Nail),
            typeof(Grenade),
            typeof(Coin),
            typeof(Harpoon),
            typeof(BlackHoleProjectile),
            typeof(GasolineProjectile),
            typeof(GasolineStain),
            typeof(Bloodstain),
            typeof(Explosion),
            typeof(MuzzleFlash),
            typeof(RevolverBeam),
            typeof(ContinuousBeam),
        };

        /// <summary>
        /// One snapshot for the link, or null when the anchor is not set or
        /// nothing is in the world.
        /// </summary>
        internal static Effects Read(UnityBlockWorld owner, ulong seq, uint worldId)
        {
            if (!owner.Anchored || worldId == 0)
            {
                return null;
            }

            var items = new List<Effect>();
            var sources = new List<Component>();
            var seen = new HashSet<int>();
            foreach (Type type in Tracked)
            {
                if (items.Count >= MaxEffects)
                {
                    break;
                }

                UnityEngine.Object[] found;
                try
                {
                    found = UnityEngine.Object.FindObjectsOfType(type);
                }
                catch (Exception)
                {
                    // A game update that removes a type must not kill the link.
                    continue;
                }

                int taken = 0;
                foreach (UnityEngine.Object obj in found)
                {
                    if (taken >= PerType)
                    {
                        break;
                    }
                    var component = obj as Component;
                    if (component == null || !seen.Add(component.GetInstanceID()))
                    {
                        continue;
                    }

                    EffectKind? kind = KindOf(component);
                    if (!kind.HasValue)
                    {
                        continue;
                    }

                    Vector3? mapped = owner.MapToMinecraft(component.transform.position);
                    if (!mapped.HasValue)
                    {
                        continue;
                    }

                    items.Add(Build(component, kind.Value, mapped.Value));
                    sources.Add(component);
                    taken++;
                }
            }

            AddPoisonClouds(owner, items, seen);

            if (items.Count == 0)
            {
                return null;
            }

            if (items.Count > MaxEffects)
            {
                Vector3 focus = Vector3.zero;
                if (Camera.main != null)
                {
                    Vector3? mappedFocus = owner.MapToMinecraft(Camera.main.transform.position);
                    if (mappedFocus.HasValue)
                    {
                        focus = mappedFocus.Value;
                    }
                }

                items = Select(items, sources, focus);
            }

            return new Effects
            {
                Seq = seq,
                WorldId = worldId,
                Items = items,
            };
        }

        /// <summary>
        /// The layers ULTRAKILL's effect objects occupy, so the picture capture
        /// can render them. Zero when nothing tracked is in the scene.
        /// </summary>
        internal static int LayerMask()
        {
            int mask = 0;
            foreach (Type type in Tracked)
            {
                UnityEngine.Object[] found;
                try
                {
                    found = UnityEngine.Object.FindObjectsOfType(type);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (UnityEngine.Object obj in found)
                {
                    var component = obj as Component;
                    if (component == null)
                    {
                        continue;
                    }

                    mask |= 1 << component.gameObject.layer;
                    foreach (Transform child in component.GetComponentsInChildren<Transform>(true))
                    {
                        mask |= 1 << child.gameObject.layer;
                    }
                }
            }

            foreach (UnityEngine.Object obj in UnityEngine.Object.FindObjectsOfType(typeof(Minotaur)))
            {
                var minotaur = obj as Minotaur;
                if (minotaur == null)
                {
                    continue;
                }

                AddLayers(ref mask, Field(minotaur, "toxicCloud"));
                AddLayers(ref mask, Field(minotaur, "toxicCloudLong"));
            }

            return mask;
        }

        private static void AddLayers(ref int mask, GameObject root)
        {
            if (root == null)
            {
                return;
            }

            mask |= 1 << root.layer;
            foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            {
                mask |= 1 << child.gameObject.layer;
            }
        }

        /// <summary>
        /// The Minotaur's poison clouds. They are GameObjects on the enemy
        /// (`toxicCloud` and `toxicCloudLong`), not a component type of their
        /// own, so they are read from each Minotaur in the scene.
        /// </summary>
        private static void AddPoisonClouds(
            UnityBlockWorld owner,
            List<Effect> items,
            HashSet<int> seen)
        {
            foreach (UnityEngine.Object obj in UnityEngine.Object.FindObjectsOfType(typeof(Minotaur)))
            {
                var minotaur = obj as Minotaur;
                if (minotaur == null)
                {
                    continue;
                }

                AddPoisonCloud(owner, items, seen, Field(minotaur, "toxicCloud"));
                AddPoisonCloud(owner, items, seen, Field(minotaur, "toxicCloudLong"));
            }
        }

        /// <summary>
        /// The Minotaur's cloud fields are private, so they are read the same
        /// way the rest of the plugin reads private game state.
        /// </summary>
        private static GameObject Field(Minotaur minotaur, string name)
        {
            return AccessTools.Field(typeof(Minotaur), name)?.GetValue(minotaur) as GameObject;
        }

        private static void AddPoisonCloud(
            UnityBlockWorld owner,
            List<Effect> items,
            HashSet<int> seen,
            GameObject cloud)
        {
            if (cloud == null || !cloud.activeInHierarchy || !seen.Add(cloud.GetInstanceID()))
            {
                return;
            }

            Vector3? mapped = owner.MapToMinecraft(cloud.transform.position);
            if (!mapped.HasValue)
            {
                return;
            }

            Vector3 scale = cloud.transform.lossyScale;
            items.Add(new Effect
            {
                Id = unchecked((uint)cloud.GetInstanceID()),
                Kind = EffectKind.PoisonCloud,
                X = mapped.Value.x,
                Y = mapped.Value.y,
                Z = mapped.Value.z,
                Rw = 1f,
                Scale = Mathf.Clamp(
                    Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)) * 0.5f,
                    0.001f,
                    100f),
                Stuck = true,
            });
        }

        private static EffectKind? KindOf(Component component)
        {
            if (component is Nail)
            {
                return EffectKind.Nail;
            }

            if (component is Coin)
            {
                return EffectKind.Coin;
            }

            if (component is Harpoon)
            {
                return EffectKind.Harpoon;
            }

            if (component is BlackHoleProjectile)
            {
                return EffectKind.BlackHole;
            }

            if (component is GasolineProjectile || component is GasolineStain)
            {
                return EffectKind.Gasoline;
            }

            if (component is Bloodstain)
            {
                return EffectKind.Blood;
            }

            if (component is Explosion)
            {
                return EffectKind.Explosion;
            }

            if (component is MuzzleFlash)
            {
                return EffectKind.MuzzleFlash;
            }

            if (component is RevolverBeam || component is ContinuousBeam)
            {
                return EffectKind.Beam;
            }

            if (component is Grenade)
            {
                // Rockets and grenades share the Grenade component; the object
                // name is what tells them apart.
                return component.gameObject.name.IndexOf("Rocket", StringComparison.OrdinalIgnoreCase) >= 0
                    ? EffectKind.Rocket
                    : EffectKind.Grenade;
            }

            return null;
        }

        private static Effect Build(Component component, EffectKind kind, Vector3 mapped)
        {
            Transform transform = component.transform;
            Quaternion rotation = transform.rotation;
            Vector3 scale = transform.lossyScale;
            Vector3 velocity = Vector3.zero;
            Rigidbody body = component.GetComponent<Rigidbody>();
            if (body != null && !body.isKinematic)
            {
                velocity = body.velocity;
            }

            bool stain = kind == EffectKind.Gasoline || kind == EffectKind.Blood;
            bool stuck = stain
                || kind == EffectKind.Explosion
                || kind == EffectKind.MuzzleFlash
                || kind == EffectKind.Beam
                || velocity.sqrMagnitude < StuckSpeedSq;

            // Unity is 2 units per block with x mirrored; the wire is Minecraft
            // blocks per second in Minecraft's own axes.
            float size = 1f;
            if (stain)
            {
                size = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)) * 0.5f;
            }

            return new Effect
            {
                Id = unchecked((uint)component.GetInstanceID()),
                Kind = kind,
                X = mapped.x,
                Y = mapped.y,
                Z = mapped.z,
                Rx = rotation.x,
                Ry = rotation.y,
                Rz = rotation.z,
                Rw = rotation.w,
                Vx = -velocity.x * 0.5f,
                Vy = velocity.y * 0.5f,
                Vz = velocity.z * 0.5f,
                Scale = Mathf.Clamp(size, 0.001f, 100f),
                TtlMs = 0,
                Stuck = stuck,
            };
        }

        /// <summary>
        /// Trim an over-full list without letting one family starve the other:
        /// player objects get at most <see cref="PlayerBudget"/>, enemies share
        /// the rest, and any unused room goes back to the other family. Only
        /// runs during a flood, so the owner lookup costs nothing normally.
        /// </summary>
        private static List<Effect> Select(
            List<Effect> items,
            List<Component> sources,
            Vector3 focus)
        {
            var player = new List<Effect>();
            var enemy = new List<Effect>();
            for (int index = 0; index < items.Count; index++)
            {
                Component source = sources[index];
                bool isEnemy = source != null
                    && source.GetComponentInParent<EnemyIdentifier>() != null;
                (isEnemy ? enemy : player).Add(items[index]);
            }

            Comparison<Effect> byDistance =
                (left, right) => Distance(left, focus).CompareTo(Distance(right, focus));
            player.Sort(byDistance);
            enemy.Sort(byDistance);

            var result = new List<Effect>(MaxEffects);
            int playerTaken = Math.Min(player.Count, PlayerBudget);
            result.AddRange(player.GetRange(0, playerTaken));
            int enemyTaken = Math.Min(enemy.Count, MaxEffects - result.Count);
            result.AddRange(enemy.GetRange(0, enemyTaken));
            int room = MaxEffects - result.Count;
            if (room > 0 && player.Count > playerTaken)
            {
                result.AddRange(player.GetRange(
                    playerTaken, Math.Min(room, player.Count - playerTaken)));
            }

            return result;
        }

        /// <summary>Squared distance from the focus point, for the nearest-first cap.</summary>
        private static float Distance(Effect effect, Vector3 focus)
        {
            double dx = effect.X - focus.x;
            double dy = effect.Y - focus.y;
            double dz = effect.Z - focus.z;
            return (float)(dx * dx + dy * dy + dz * dz);
        }
    }
}
