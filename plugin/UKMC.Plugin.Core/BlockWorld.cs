// SPDX-License-Identifier: MIT
// The block world the plugin keeps from the link: the section cache, the
// block definitions, and the mesh work the Unity view drains.

using System;
using System.Collections.Generic;
using UKMC.Protocol;

namespace UKMC.Plugin.Core
{
    /// <summary>One section coordinate, usable as a dictionary key.</summary>
    public struct SectionKey : IEquatable<SectionKey>
    {
        public SectionKey(int x, int y, int z)
        {
            this.X = x;
            this.Y = y;
            this.Z = z;
        }

        public int X { get; }

        public int Y { get; }

        public int Z { get; }

        public bool Equals(SectionKey other)
        {
            return this.X == other.X && this.Y == other.Y && this.Z == other.Z;
        }

        public override bool Equals(object obj)
        {
            return obj is SectionKey other && this.Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = this.X * 397;
                hash = (hash ^ this.Y) * 397;
                return hash ^ this.Z;
            }
        }

        public override string ToString()
        {
            return this.X + "," + this.Y + "," + this.Z;
        }
    }

    /// <summary>
    /// The block-to-Unity mapping, fixed when the world opens.
    ///
    /// One Minecraft block is two Unity units, x is mirrored because Unity is
    /// left-handed and Minecraft right-handed, and y and z keep their
    /// direction. The wire player position is Minecraft's entity position,
    /// which is the feet, and the anchor pairs it with V1's Unity feet at the
    /// same moment. The offsets then cancel out as long as the puppet keeps
    /// the player at V1's pose.
    /// </summary>
    public struct BlockAnchor
    {
        public const float UnitsPerBlock = 2f;

        private double[] player;

        private float[] v1;

        public uint WorldId { get; private set; }

        public bool IsSet
        {
            get { return this.player != null && this.v1 != null; }
        }

        public void Set(uint worldId, double[] player, float[] v1)
        {
            if (player == null || player.Length < 3)
            {
                throw new ArgumentException("player position needs 3 values", nameof(player));
            }

            if (v1 == null || v1.Length < 3)
            {
                throw new ArgumentException("V1 position needs 3 values", nameof(v1));
            }

            this.WorldId = worldId;
            this.player = new[] { player[0], player[1], player[2] };
            this.v1 = new[] { v1[0], v1[1], v1[2] };
        }

        public void Clear()
        {
            this.player = null;
            this.v1 = null;
        }

        public void Map(int bx, int by, int bz, out float x, out float y, out float z)
        {
            if (!this.IsSet)
            {
                throw new InvalidOperationException("block anchor is not set");
            }

            x = this.v1[0] - (float)(bx - this.player[0]) * UnitsPerBlock;
            y = this.v1[1] + (float)(by - this.player[1]) * UnitsPerBlock;
            z = this.v1[2] + (float)(bz - this.player[2]) * UnitsPerBlock;
        }
    }

    /// <summary>
    /// The current world's sections and block definitions. Safe to use from
    /// the link thread and the Unity main thread at once; every member locks.
    /// </summary>
    public sealed class BlockWorld
    {
        private readonly object gate = new object();
        private readonly Dictionary<SectionKey, Section> sections =
            new Dictionary<SectionKey, Section>();
        private readonly HashSet<SectionKey> pending = new HashSet<SectionKey>();
        private readonly List<SectionKey> removed = new List<SectionKey>();
        private BlockPalette palette = new BlockPalette();
        private uint worldId;
        private double[] player;
        private float[] playerRot;
        private bool anchorReset;

        /// <summary>A teleport-sized jump in the player position.</summary>
        public const double JumpDistance = 4.0;

        /// <summary>The open world id, 0 when no world is open.</summary>
        public uint WorldId
        {
            get
            {
                lock (this.gate)
                {
                    return this.worldId;
                }
            }
        }

        /// <summary>The last Minecraft player position, null before one arrives.</summary>
        public double[] PlayerPos
        {
            get
            {
                lock (this.gate)
                {
                    return this.player;
                }
            }
        }

        public int Count
        {
            get
            {
                lock (this.gate)
                {
                    return this.sections.Count;
                }
            }
        }

        /// <summary>A world opened or replaced: drop everything from the old one.</summary>
        public void Open(World world)
        {
            lock (this.gate)
            {
                this.worldId = world.Id;
                this.palette = new BlockPalette();
                this.sections.Clear();
                this.pending.Clear();
                this.removed.Clear();
                // world.at is the camera (eye) position, while the anchor
                // pairs V1's feet with the player's feet. Wait for `player`.
                this.player = null;
                this.playerRot = null;
                this.anchorReset = false;
            }
        }

        /// <summary>The world closed; the link stays open.</summary>
        public void Close(WorldClose close)
        {
            lock (this.gate)
            {
                if (close.Id != this.worldId)
                {
                    return;
                }

                this.worldId = 0;
                this.sections.Clear();
                this.pending.Clear();
                this.removed.Clear();
                this.player = null;
            }
        }

        public void Define(BlockDef block)
        {
            if (block == null || block.Id == 0)
            {
                return;
            }

            lock (this.gate)
            {
                this.palette.Define(block);
            }
        }

        /// <summary>
        /// Decode and cache one section payload. Returns false when it was
        /// ignored, for another world or an undecodable payload.
        /// </summary>
        public bool AddSection(byte[] payload)
        {
            if (payload == null)
            {
                return false;
            }

            Section section;
            try
            {
                section = Section.Decode(payload);
            }
            catch (ProtocolException)
            {
                // The link layer owns closing a session on a bad message; the
                // world only ignores it here.
                return false;
            }

            lock (this.gate)
            {
                if (section.WorldId != this.worldId)
                {
                    return false;
                }

                var key = new SectionKey(section.Sx, section.Sy, section.Sz);
                this.sections[key] = section;
                this.pending.Add(key);
                return true;
            }
        }

        public void Unload(SectionUnload unload)
        {
            if (unload == null)
            {
                return;
            }

            lock (this.gate)
            {
                if (unload.WorldId != this.worldId || unload.Sections == null)
                {
                    return;
                }

                foreach (int[] coords in unload.Sections)
                {
                    if (coords == null || coords.Length < 3)
                    {
                        continue;
                    }

                    var key = new SectionKey(coords[0], coords[1], coords[2]);
                    if (this.sections.Remove(key))
                    {
                        this.pending.Remove(key);
                        this.removed.Add(key);
                    }
                }
            }
        }

        public void MovePlayer(Player player)
        {
            if (player == null || player.Pos == null)
            {
                return;
            }

            lock (this.gate)
            {
                if (player.WorldId != this.worldId || player.Pos == null)
                {
                    return;
                }

                // A jump this large is the puppet teleporting the body onto
                // V1, so the old anchor pairs two different moments and must
                // be rebuilt from the new position.
                if (this.player != null && Distance(this.player, player.Pos) > JumpDistance)
                {
                    this.anchorReset = true;
                }

                this.player = player.Pos;
                this.playerRot = player.Rot;
            }
        }

        /// <summary>The last player rotation [yaw, pitch], null before one arrives.</summary>
        public float[] PlayerRot
        {
            get
            {
                lock (this.gate)
                {
                    return this.playerRot;
                }
            }
        }

        /// <summary>True once after the player position jumped (a teleport).</summary>
        public bool TakeAnchorReset()
        {
            lock (this.gate)
            {
                bool reset = this.anchorReset;
                this.anchorReset = false;
                return reset;
            }
        }

        private static double Distance(double[] a, double[] b)
        {
            double dx = a[0] - b[0];
            double dy = a[1] - b[1];
            double dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>Section coordinates the view must destroy, oldest first.</summary>
        public List<SectionKey> TakeRemoved()
        {
            lock (this.gate)
            {
                var copy = new List<SectionKey>(this.removed);
                this.removed.Clear();
                return copy;
            }
        }

        /// <summary>
        /// Mesh the nearest pending section. Returns false when nothing is
        /// pending. The section stays cached after its mesh is taken.
        /// </summary>
        public bool TryTakeNearest(out SectionKey key, out SectionMesh mesh)
        {
            lock (this.gate)
            {
                key = default(SectionKey);
                mesh = null;
                if (this.pending.Count == 0)
                {
                    return false;
                }

                SectionKey best = default(SectionKey);
                double bestDistance = double.MaxValue;
                foreach (SectionKey candidate in this.pending)
                {
                    double distance = this.Distance(candidate);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = candidate;
                    }
                }

                this.pending.Remove(best);
                Section section;
                if (!this.sections.TryGetValue(best, out section))
                {
                    return false;
                }

                mesh = SectionMesher.Build(section, this.palette, this.SolidAt);
                key = best;
                return true;
            }
        }

        private double Distance(SectionKey key)
        {
            double cx = key.X * SectionMesher.Side + SectionMesher.Side / 2.0;
            double cy = key.Y * SectionMesher.Side + SectionMesher.Side / 2.0;
            double cz = key.Z * SectionMesher.Side + SectionMesher.Side / 2.0;
            if (this.player != null)
            {
                cx -= this.player[0];
                cy -= this.player[1];
                cz -= this.player[2];
            }

            return cx * cx + cy * cy + cz * cz;
        }

        /// <summary>
        /// Whether the world block is a full cube, for face culling. A
        /// missing neighbour is open, so a face is drawn rather than a hole
        /// appearing at the edge of the streamed view.
        /// </summary>
        private bool SolidAt(int x, int y, int z)
        {
            Section section;
            var key = new SectionKey(x >> 4, y >> 4, z >> 4);
            if (!this.sections.TryGetValue(key, out section))
            {
                return false;
            }

            int index = ((y & 15) * 16 + (z & 15)) * 16 + (x & 15);
            return this.palette.Get(SectionMesher.BlockAt(section.Data, index)).Full;
        }
    }
}
