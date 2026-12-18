// SPDX-License-Identifier: MIT
// What the empty-arena sweep keeps while V1 drives.

namespace UKMC.Plugin.Core
{
    /// <summary>
    /// One collider described for the arena sweep. The host fills it from
    /// Unity, the decision stays here so it is testable without the game.
    /// </summary>
    public struct ArenaCollider
    {
        public ArenaCollider(bool isTrigger, bool isPlayer, bool isSection, bool isActor, bool isKillVolume)
        {
            this.IsTrigger = isTrigger;
            this.IsPlayer = isPlayer;
            this.IsSection = isSection;
            this.IsActor = isActor;
            this.IsKillVolume = isKillVolume;
        }

        /// <summary>
        /// A trigger keeps its volume: hurt zones, kill zones, checkpoints and
        /// water are all triggers, and none of them blocks movement.
        /// </summary>
        public bool IsTrigger { get; }

        /// <summary>Part of V1, its collider or its camera rig.</summary>
        public bool IsPlayer { get; }

        /// <summary>One of our streamed Minecraft section colliders.</summary>
        public bool IsSection { get; }

        /// <summary>
        /// Something the game drives: a Rigidbody or a CharacterController
        /// (enemies, props, the player's own controller).
        /// </summary>
        public bool IsActor { get; }

        /// <summary>
        /// A kill floor or out-of-bounds volume. While V1 drives, Minecraft
        /// owns death and respawn, so these stop acting even though they are
        /// triggers.
        /// </summary>
        public bool IsKillVolume { get; }

        /// <summary>
        /// True for ULTRAKILL's static level geometry, the walls and floors
        /// that must not compete with Minecraft's collision while V1 drives,
        /// and for kill volumes, which must not kill V1 behind Minecraft's
        /// back.
        /// </summary>
        public bool ShouldDisable
        {
            get
            {
                return this.IsKillVolume
                    || (!this.IsTrigger && !this.IsPlayer && !this.IsSection && !this.IsActor);
            }
        }
    }
}
