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

        /// <summary>The paired Minecraft feet, null before a pairing.</summary>
        public double[] PlayerFeet
        {
            get { return this.player; }
        }

        /// <summary>The paired V1 feet, null before a pairing.</summary>
        public float[] V1Feet
        {
            get { return this.v1; }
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

        /// <summary>
        /// The Minecraft block coordinate a Unity position maps back to, the
        /// inverse of <see cref="Map"/>.
        /// </summary>
        public void Unmap(float x, float y, float z, out double bx, out double by, out double bz)
        {
            if (!this.IsSet)
            {
                throw new InvalidOperationException("block anchor is not set");
            }

            bx = this.player[0] + (this.v1[0] - x) / UnitsPerBlock;
            by = this.player[1] + (y - this.v1[1]) / UnitsPerBlock;
            bz = this.player[2] + (z - this.v1[2]) / UnitsPerBlock;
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
        private int horizonRenderFps;
        private bool anchorReset;
        private long nonAirCells;

        /// <summary>
        /// Horizon's last reported render rate in frames per second, or 0
        /// before the mod has reported one.
        /// </summary>
        public int HorizonRenderFps
        {
            get
            {
                lock (this.gate)
                {
                    return this.horizonRenderFps;
                }
            }
        }

        /// <summary>
        /// Compute the target ULTRAKILL frame cap from Horizon's measured
        /// render rate. Below 60 fps ULTRAKILL matches Horizon so the two
        /// games stay in lockstep under heavy load or a low cap. At 60 fps
        /// and above ULTRAKILL runs at 60 minimum, or 75% of Horizon rounded
        /// to the nearest 45, with dedicated smooth ratios for 120 fps (75)
        /// and 144 fps (90).
        /// </summary>
        public static int TargetUltrakillFps(int horizonFps)
        {
            if (horizonFps <= 0)
            {
                return 60;
            }

            if (horizonFps < 60)
            {
                return horizonFps < 20 ? 20 : horizonFps;
            }

            if (horizonFps >= 115 && horizonFps <= 125)
            {
                return 75;
            }

            if (horizonFps >= 138 && horizonFps <= 150)
            {
                return 90;
            }

            int stepped = (int)Math.Round((horizonFps * 0.75) / 45.0) * 45;
            if (stepped < 60)
            {
                return 60;
            }

            return stepped > 240 ? 240 : stepped;
        }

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

        /// <summary>Block ids defined for this world, a diagnostic.</summary>
        public int PaletteCount
        {
            get
            {
                lock (this.gate)
                {
                    return this.palette.Count;
                }
            }
        }

        /// <summary>Non-air cells received so far, a diagnostic.</summary>
        public long NonAirCells
        {
            get
            {
                lock (this.gate)
                {
                    return this.nonAirCells;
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
                this.nonAirCells = 0;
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
                for (int index = 0; index < SectionMesher.Cells; index++)
                {
                    if (SectionMesher.BlockAt(section.Data, index) != 0)
                    {
                        this.nonAirCells++;
                    }
                }

                bool existed = this.sections.ContainsKey(key);
                this.sections[key] = section;
                this.pending.Add(key);
                if (existed)
                {
                    this.MarkLoadedNeighboursPendingLocked(key);
                }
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
                        this.MarkLoadedNeighboursPendingLocked(key);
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
                if (player.RenderFps.HasValue && player.RenderFps.Value > 0)
                {
                    this.horizonRenderFps = player.RenderFps.Value;
                }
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

        /// <summary>
        /// Re-queue every cached section for meshing. Called after a Unity
        /// scene load destroys the section GameObjects while the link's block
        /// cache stays alive.
        /// </summary>
        public void MarkAllPending()
        {
            lock (this.gate)
            {
                foreach (SectionKey key in this.sections.Keys)
                {
                    this.pending.Add(key);
                }
            }
        }

        /// <summary>
        /// Re-queue any cached section that is not present in the caller's
        /// live set.
        /// </summary>
        public void MarkMissingPending(ICollection<SectionKey> live)
        {
            lock (this.gate)
            {
                foreach (SectionKey key in this.sections.Keys)
                {
                    if (live == null || !live.Contains(key))
                    {
                        this.pending.Add(key);
                    }
                }
            }
        }

        private void MarkLoadedNeighboursPendingLocked(SectionKey key)
        {
            SectionKey[] neighbours =
            {
                new SectionKey(key.X + 1, key.Y, key.Z),
                new SectionKey(key.X - 1, key.Y, key.Z),
                new SectionKey(key.X, key.Y + 1, key.Z),
                new SectionKey(key.X, key.Y - 1, key.Z),
                new SectionKey(key.X, key.Y, key.Z + 1),
                new SectionKey(key.X, key.Y, key.Z - 1),
            };
            foreach (SectionKey neighbour in neighbours)
            {
                if (this.sections.ContainsKey(neighbour))
                {
                    this.pending.Add(neighbour);
                }
            }
        }

        /// <summary>Whether one section is waiting to be meshed.</summary>
        public bool IsPending(SectionKey key)
        {
            lock (this.gate)
            {
                return this.pending.Contains(key);
            }
        }

        /// <summary>Whether one section's block data is cached.</summary>
        public bool HasSection(SectionKey key)
        {
            lock (this.gate)
            {
                return this.sections.ContainsKey(key);
            }
        }

        /// <summary>How many sections are waiting to be meshed.</summary>
        public int PendingCount
        {
            get
            {
                lock (this.gate)
                {
                    return this.pending.Count;
                }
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
            BlockMaterial material = this.MaterialAt(x, y, z);
            return material != null && material.Full;
        }

        /// <summary>
        /// The Unity y of the first open block above a position, scanning at
        /// most limit units up through the block column. False when no
        /// opening is found, without an anchor, or before the world loads.
        /// </summary>
        public bool TrySurfaceAbove(BlockAnchor anchor, float x, float y, float z, float limit, out float surface)
        {
            lock (this.gate)
            {
                surface = 0f;
                if (!anchor.IsSet)
                {
                    return false;
                }

                double bx, by, bz;
                anchor.Unmap(x, y, z, out bx, out by, out bz);
                int blockX = (int)Math.Floor(bx);
                int blockY = (int)Math.Floor(by);
                int blockZ = (int)Math.Floor(bz);
                int steps = Math.Max(1, (int)Math.Ceiling(limit / BlockAnchor.UnitsPerBlock));
                for (int step = 1; step <= steps; step++)
                {
                    BlockMaterial material = this.MaterialAt(blockX, blockY + step, blockZ);
                    if (material == null || !material.Solid)
                    {
                        float mappedX;
                        float mappedY;
                        float mappedZ;
                        anchor.Map(blockX, blockY + step, blockZ, out mappedX, out mappedY, out mappedZ);
                        surface = mappedY;
                        return true;
                    }
                }

                return false;
            }
        }

        private BlockMaterial MaterialAt(int x, int y, int z)
        {
            Section section;
            var key = new SectionKey(x >> 4, y >> 4, z >> 4);
            if (!this.sections.TryGetValue(key, out section))
            {
                return null;
            }

            int index = ((y & 15) * 16 + (z & 15)) * 16 + (x & 15);
            return this.palette.Get(SectionMesher.BlockAt(section.Data, index));
        }

        /// <summary>
        /// One block's picture mark for diagnostics: # full, + solid, . open,
        /// ? a section that is not loaded.
        /// </summary>
        public char Mark(int x, int y, int z)
        {
            lock (this.gate)
            {
                BlockMaterial material = this.MaterialAt(x, y, z);
                if (material == null)
                {
                    return '?';
                }

                return material.Full ? '#' : material.Solid ? '+' : '.';
            }
        }

        /// <summary>
        /// Whether the world block at a Unity position is solid (full or a
        /// partial shape), for diagnostics and the lift. False without an
        /// anchor.
        /// </summary>
        public bool SolidAtPosition(BlockAnchor anchor, float x, float y, float z)
        {
            lock (this.gate)
            {
                if (!anchor.IsSet)
                {
                    return false;
                }

                double bx, by, bz;
                anchor.Unmap(x, y, z, out bx, out by, out bz);
                BlockMaterial material = this.MaterialAt(
                    (int)Math.Floor(bx), (int)Math.Floor(by), (int)Math.Floor(bz));
                return material != null && material.Solid;
            }
        }

        /// <summary>
        /// A text picture of the blocks around one position, a header line per
        /// y and one row per z from the highest y down: # a full block, + a
        /// partial shape, . air, ? a section that is not loaded.
        /// </summary>
        public string Dump(int cx, int cy, int cz, int radius)
        {
            var text = new System.Text.StringBuilder();
            lock (this.gate)
            {
                for (int y = cy + radius; y >= cy - radius; y--)
                {
                    text.Append("y ").Append(y).Append('\n');
                    for (int z = cz - radius; z <= cz + radius; z++)
                    {
                        for (int x = cx - radius; x <= cx + radius; x++)
                        {
                            Section section;
                            if (!this.sections.TryGetValue(
                                    new SectionKey(x >> 4, y >> 4, z >> 4), out section))
                            {
                                text.Append('?');
                                continue;
                            }

                            int index = ((y & 15) * 16 + (z & 15)) * 16 + (x & 15);
                            BlockMaterial material =
                                this.palette.Get(SectionMesher.BlockAt(section.Data, index));
                            text.Append(material.Full ? '#' : material.Solid ? '+' : '.');
                        }

                        text.Append('\n');
                    }
                }
            }

            return text.ToString();
        }
    }
}
