// SPDX-License-Identifier: MIT
// The Unity snapshot source: V1's pose and the HUD values from the running game.

using System;
using System.Reflection;
using UKMC.Protocol;
using UnityEngine;

namespace UKMC.Plugin.BepInEx
{
    /// <summary>
    /// Reads V1's pose and HUD from the running game.
    ///
    /// The wire wants Minecraft world blocks and degrees. ULTRAKILL uses two
    /// Unity units per Minecraft block, so positions and velocities divide by
    /// two. Rotation is the camera's Unity euler angles wrapped into the
    /// protocol ranges.
    ///
    /// Every value comes from a member checked against the local
    /// Assembly-CSharp build. The hud shape has no generic ammo or rank name in
    /// the game, so ammo is -1 (not applicable), the rank label is a
    /// provisional map of rankIndex, and the parry warning stays false until
    /// the arm work owns it.
    /// </summary>
    internal sealed class UnityGameSnapshot : IGameSnapshotSource
    {
        private const float UnitsPerBlock = 2f;

        private readonly UnityBlockWorld blockWorld;

        /// <summary>The last yaw with a usable horizontal direction.</summary>
        private float lastYaw;

        public UnityGameSnapshot(UnityBlockWorld blockWorld)
        {
            this.blockWorld = blockWorld;
        }

        private static readonly FieldInfo StyleMeter = typeof(StyleHUD).GetField(
            "currentMeter", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo Difficulty = typeof(NewMovement).GetField(
            "difficulty", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo Stamina = typeof(NewMovement).GetField(
            "stamina", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // The assembly carries no rank-name string, so this maps rankIndex.
        // Cosmetic until the HUD work verifies it in game.
        private static readonly string[] RankLabels =
        {
            "D", "C", "B", "A", "S", "SS", "SSS", "ULT",
        };

        public UKMC.Protocol.State ReadState(uint worldId, ulong seq)
        {
            NewMovement player = MonoSingleton<NewMovement>.Instance;
            CameraController camera = MonoSingleton<CameraController>.Instance;
            if (player == null || camera == null || camera.cam == null || player.rb == null)
            {
                return null;
            }

            // A menu camera is not a pose worth following: sending it would
            // drag the Minecraft player around while the game is in its menu.
            string scene = SceneHelper.CurrentScene;
            if (Time.timeScale <= 0f
                || string.IsNullOrEmpty(scene)
                || scene.IndexOf("Menu", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return null;
            }

            // Never publish unanchored fallback coordinates: before the block
            // world has paired V1 with the player's current Minecraft position,
            // raw Unity/2 coordinates would teleport the puppet across the world
            // on F7 (for example into a cave at y = -0.5).
            if (this.blockWorld == null || !this.blockWorld.Anchored)
            {
                return null;
            }

            Transform view = camera.cam.transform;
            // Unity is left-handed and Minecraft right-handed: the wire uses
            // Minecraft's convention, so x is mirrored, as upstream's Coords
            // does. Yaw and pitch come from the forward vector rather than
            // Euler angles, which swap and flip axes once the camera rolls or
            // looks near vertical. Pitch stays positive-down like Minecraft's.
            Vector3 forward = view.forward;
            Vector3 right = view.right;
            Vector3 up = view.up;
            // Straight up or down the horizontal part vanishes and yaw is
            // undefined, so the last stable yaw is kept instead of letting
            // atan2 snap between values.
            float horizontal = new Vector2(forward.x, forward.z).magnitude;
            float yaw = horizontal > 0.001f
                ? Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg
                : this.lastYaw;
            this.lastYaw = yaw;
            float pitch = Mathf.Asin(Mathf.Clamp(-forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float roll = Mathf.Atan2(-right.y, up.y) * Mathf.Rad2Deg;
            Vector3 eye = this.MapOrConvert(view.position);
            Vector3 feet = this.MapOrConvert(new Vector3(
                player.transform.position.x,
                player.playerCollider != null
                    ? player.playerCollider.bounds.min.y
                    : player.transform.position.y,
                player.transform.position.z));
            Vector3 velocity = player.rb.velocity / UnitsPerBlock;
            velocity.x = -velocity.x;
            bool grounded = player.gc != null && player.gc.onGround;

            return new UKMC.Protocol.State
            {
                Seq = seq,
                WorldId = worldId,
                Mode = WorldMode.V1,
                Pos = new double[] { eye.x, eye.y, eye.z },
                Rot = new float[] { yaw, pitch, roll },
                Fov = camera.cam.fieldOfView,
                Feet = new double[] { feet.x, feet.y, feet.z },
                Velocity = new double[] { velocity.x, velocity.y, velocity.z },
                OnGround = grounded,
            };
        }

        /// <summary>
        /// A ULTRAKILL position in Minecraft coordinates through the pairing.
        /// Without one (before the anchor exists) the raw halves convention
        /// is used, which the mod refuses to follow while it is far away.
        /// </summary>
        private Vector3 MapOrConvert(Vector3 position)
        {
            Vector3? mapped = this.blockWorld != null ? this.blockWorld.MapToMinecraft(position) : null;
            if (mapped.HasValue)
            {
                return mapped.Value;
            }

            Vector3 fallback = position / UnitsPerBlock;
            fallback.x = -fallback.x;
            return fallback;
        }

        public Hud ReadHud(ulong seq)
        {
            NewMovement player = MonoSingleton<NewMovement>.Instance;
            if (player == null)
            {
                return null;
            }

            float health = Mathf.Clamp(player.hp - player.antiHp, 0f, 1000000f);
            float maxHealth = Mathf.Clamp(MaxHealth(player), 0.001f, 1000000f);
            float? stamina = StaminaFraction(player);
            float hardDamage = Mathf.Clamp(player.antiHp, 0f, 1000000f);

            StatsManager stats = MonoSingleton<StatsManager>.Instance;
            StyleHUD style = MonoSingleton<StyleHUD>.Instance;
            GunControl guns = MonoSingleton<GunControl>.Instance;
            FistControl fists = MonoSingleton<FistControl>.Instance;

            int slot = guns != null ? Mathf.Clamp(guns.currentSlotIndex + 1, 1, 5) : 1;
            string weaponName = guns != null && guns.currentWeapon != null
                ? Shorten(guns.currentWeapon.name, 32)
                : string.Empty;
            bool alt = false;
            if (guns != null && guns.currentWeapon != null)
            {
                WeaponIdentifier identifier = guns.currentWeapon.GetComponent<WeaponIdentifier>();
                alt = identifier != null && identifier.alternateVersion;
            }

            return new Hud
            {
                Seq = seq,
                Visible = true,
                Health = health,
                MaxHealth = maxHealth,
                Stamina = stamina,
                HardDamage = hardDamage,
                Style = new HudStyle
                {
                    Rank = style != null ? RankLabel(style.rankIndex) : string.Empty,
                    Meter = style != null ? MeterFraction(style) : 0f,
                    Score = stats != null ? (uint)Math.Max(0, stats.stylePoints) : 0u,
                },
                Weapon = new HudWeapon
                {
                    Slot = (byte)slot,
                    Name = weaponName,
                    Variation = guns != null
                        ? (byte)Mathf.Clamp(guns.currentVariationIndex, 0, 255)
                        : (byte)0,
                    Alt = alt,
                    Ammo = -1,
                    MaxAmmo = -1,
                },
                Arm = ArmName(fists),
                Parry = new HudParry { Warning = false, WindowMs = 0 },
                Notice = new HudNotice { Text = string.Empty, TtlMs = 0 },
            };
        }

        private static float? StaminaFraction(NewMovement player)
        {
            try
            {
                if (Stamina == null)
                {
                    return null;
                }

                object value = Stamina.GetValue(player);
                return value is float stamina ? Mathf.Clamp01(stamina) : (float?)null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static float MaxHealth(NewMovement player)
        {
            // GetHealth's own cap: 100, or 200 on the hardest difficulty and
            // after repeated checkpoint restarts.
            int max = 100;
            try
            {
                if (Difficulty != null)
                {
                    int difficulty = (int)Difficulty.GetValue(player);
                    if (difficulty == 0
                        || (difficulty == 1 && player.sameCheckpointRestarts > 2))
                    {
                        max = 200;
                    }
                }
            }
            catch (Exception)
            {
                // The reflection is optional; 100 is still a valid floor.
            }

            return Math.Max(max, player.hp);
        }

        private static float MeterFraction(StyleHUD style)
        {
            try
            {
                StyleRank rank = style.currentRank;
                if (StyleMeter == null || rank == null || rank.maxMeter <= 0)
                {
                    return 0f;
                }

                return Mathf.Clamp01((float)StyleMeter.GetValue(style) / rank.maxMeter);
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private static string RankLabel(int index)
        {
            if (index < 0)
            {
                return string.Empty;
            }

            return index < RankLabels.Length
                ? RankLabels[index]
                : RankLabels[RankLabels.Length - 1];
        }

        private static string ArmName(FistControl fists)
        {
            if (fists == null)
            {
                return string.Empty;
            }

            try
            {
                if (fists.currentArmObject != null)
                {
                    return Shorten(fists.currentArmObject.name, 16);
                }
            }
            catch (Exception)
            {
                // The arm list may not be spawned yet.
            }

            return string.Empty;
        }

        private static string Shorten(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Length <= max ? text : text.Substring(0, max);
        }
    }
}
