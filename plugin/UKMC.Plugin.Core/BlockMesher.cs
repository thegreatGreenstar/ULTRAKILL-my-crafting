// SPDX-License-Identifier: MIT
// Turns block sections into collision triangle meshes for the ULTRAKILL side.

using System;
using System.Collections.Generic;
using UKMC.Protocol;

namespace UKMC.Plugin.Core
{
    /// <summary>A block's collision description, from a `block_def` message.</summary>
    public sealed class BlockMaterial
    {
        public BlockMaterial(uint id, bool solid, BlockShape shape, List<float[]> boxes)
        {
            this.Id = id;
            this.Solid = solid;
            this.Shape = shape;
            this.Boxes = boxes;
        }

        /// <summary>Air: never solid, no boxes.</summary>
        public static BlockMaterial Air { get; } =
            new BlockMaterial(0, false, BlockShape.Empty, null);

        public uint Id { get; }

        public bool Solid { get; }

        public BlockShape Shape { get; }

        /// <summary>Optional collision boxes as [x0, y0, z0, x1, y1, z1] in 0..1.</summary>
        public List<float[]> Boxes { get; }

        /// <summary>True when the block fills its whole cell.</summary>
        public bool Full
        {
            get
            {
                if (!this.Solid)
                {
                    return false;
                }

                if (this.Shape == BlockShape.Cube
                    && (this.Boxes == null || this.Boxes.Count == 0))
                {
                    return true;
                }

                if (this.Boxes != null && this.Boxes.Count == 1)
                {
                    float[] b = this.Boxes[0];
                    return b != null
                        && b.Length >= 6
                        && b[0] <= 0f && b[1] <= 0f && b[2] <= 0f
                        && b[3] >= 1f && b[4] >= 1f && b[5] >= 1f;
                }

                return false;
            }
        }
    }

    /// <summary>The block definitions of the current world, by block id.</summary>
    public sealed class BlockPalette
    {
        private readonly Dictionary<uint, BlockMaterial> materials =
            new Dictionary<uint, BlockMaterial>();

        public void Clear()
        {
            this.materials.Clear();
        }

        /// <summary>Record a definition. A repeated id keeps the first fields.</summary>
        public void Define(BlockDef def)
        {
            if (this.materials.ContainsKey(def.Id))
            {
                return;
            }

            this.materials.Add(
                def.Id,
                new BlockMaterial(def.Id, def.Solid, def.Shape, def.Boxes));
        }

        public BlockMaterial Get(uint id)
        {
            if (id == 0)
            {
                return BlockMaterial.Air;
            }

            BlockMaterial material;
            return this.materials.TryGetValue(id, out material)
                ? material
                : BlockMaterial.Air;
        }

        public int Count
        {
            get { return this.materials.Count; }
        }
    }

    /// <summary>One section's triangles in section-local block units.</summary>
    public sealed class SectionMesh
    {
        public List<float> Vertices { get; } = new List<float>();

        public List<int> Triangles { get; } = new List<int>();

        public int TriangleCount
        {
            get { return this.Triangles.Count / 3; }
        }
    }

    /// <summary>
    /// Meshes one 16x16x16 section. Full cubes get one quad per exposed face,
    /// culled against neighbouring full cubes across section borders. Partial
    /// shapes emit their boxes without culling.
    /// </summary>
    public static class SectionMesher
    {
        public const int Side = 16;
        public const int Cells = Side * Side * Side;

        // The 6 directions as (dx, dy, dz), and each face's 4 corners in
        // counter-clockwise order seen from outside (right-handed normal).
        private static readonly int[][] Directions =
        {
            new[] { 1, 0, 0 },
            new[] { -1, 0, 0 },
            new[] { 0, 1, 0 },
            new[] { 0, -1, 0 },
            new[] { 0, 0, 1 },
            new[] { 0, 0, -1 },
        };

        private static readonly float[][][] FaceCorners =
        {
            // +x
            new[] { new[] { 1f, 0f, 0f }, new[] { 1f, 1f, 0f }, new[] { 1f, 1f, 1f }, new[] { 1f, 0f, 1f } },
            // -x
            new[] { new[] { 0f, 0f, 1f }, new[] { 0f, 1f, 1f }, new[] { 0f, 1f, 0f }, new[] { 0f, 0f, 0f } },
            // +y
            new[] { new[] { 0f, 1f, 0f }, new[] { 0f, 1f, 1f }, new[] { 1f, 1f, 1f }, new[] { 1f, 1f, 0f } },
            // -y
            new[] { new[] { 0f, 0f, 0f }, new[] { 1f, 0f, 0f }, new[] { 1f, 0f, 1f }, new[] { 0f, 0f, 1f } },
            // +z
            new[] { new[] { 0f, 0f, 1f }, new[] { 1f, 0f, 1f }, new[] { 1f, 1f, 1f }, new[] { 0f, 1f, 1f } },
            // -z
            new[] { new[] { 1f, 0f, 0f }, new[] { 0f, 0f, 0f }, new[] { 0f, 1f, 0f }, new[] { 1f, 1f, 0f } },
        };

        /// <summary>
        /// Build one section. `solidAt` answers whether the world block at the
        /// given world coordinate is a full cube, so faces at section borders
        /// are culled against loaded neighbours too.
        /// </summary>
        public static SectionMesh Build(
            Section section,
            BlockPalette palette,
            Func<int, int, int, bool> solidAt)
        {
            if (section == null)
            {
                throw new ArgumentNullException(nameof(section));
            }

            if (palette == null)
            {
                throw new ArgumentNullException(nameof(palette));
            }

            var mesh = new SectionMesh();
            int originX = section.Sx * Side;
            int originY = section.Sy * Side;
            int originZ = section.Sz * Side;
            for (int index = 0; index < Cells; index++)
            {
                uint id = BlockAt(section.Data, index);
                if (id == 0)
                {
                    continue;
                }

                BlockMaterial material = palette.Get(id);
                if (!material.Solid)
                {
                    continue;
                }

                int x = index % Side;
                int z = (index / Side) % Side;
                int y = index / (Side * Side);
                int worldX = originX + x;
                int worldY = originY + y;
                int worldZ = originZ + z;
                if (material.Full)
                {
                    for (int dir = 0; dir < 6; dir++)
                    {
                        int[] d = Directions[dir];
                        if (!solidAt(worldX + d[0], worldY + d[1], worldZ + d[2]))
                        {
                            EmitFace(mesh, x, y, z, FaceCorners[dir]);
                        }
                    }
                }
                else if (material.Boxes != null)
                {
                    foreach (float[] box in material.Boxes)
                    {
                        if (box == null || box.Length < 6)
                        {
                            continue;
                        }

                        for (int dir = 0; dir < 6; dir++)
                        {
                            EmitFace(mesh, x, y, z, ScaledFace(FaceCorners[dir], box));
                        }
                    }
                }
                else
                {
                    // A shape without boxes (a slab sent without geometry) is
                    // treated as a full cube: colliding too much beats falling
                    // through the world.
                    for (int dir = 0; dir < 6; dir++)
                    {
                        EmitFace(mesh, x, y, z, FaceCorners[dir]);
                    }
                }
            }

            return mesh;
        }

        /// <summary>The block id at one cell index, 0 for air.</summary>
        public static uint BlockAt(SectionData data, int index)
        {
            var uniform = data as UniformSectionData;
            if (uniform != null)
            {
                return uniform.BlockId;
            }

            var palette = data as PaletteSectionData;
            if (palette != null
                && palette.Cells != null
                && palette.Palette != null
                && index < palette.Cells.Count)
            {
                ushort cell = palette.Cells[index];
                return cell < palette.Palette.Count ? palette.Palette[cell] : 0u;
            }

            return 0;
        }

        /// <summary>A unit face corner moved and scaled into one block box.</summary>
        private static float[][] ScaledFace(float[][] corners, float[] box)
        {
            var scaled = new float[4][];
            for (int i = 0; i < corners.Length; i++)
            {
                scaled[i] = new[]
                {
                    box[0] + corners[i][0] * (box[3] - box[0]),
                    box[1] + corners[i][1] * (box[4] - box[1]),
                    box[2] + corners[i][2] * (box[5] - box[2]),
                };
            }

            return scaled;
        }

        private static void EmitFace(SectionMesh mesh, int x, int y, int z, float[][] corners)
        {
            int start = mesh.Vertices.Count / 3;
            for (int i = 0; i < corners.Length; i++)
            {
                mesh.Vertices.Add(x + corners[i][0]);
                mesh.Vertices.Add(y + corners[i][1]);
                mesh.Vertices.Add(z + corners[i][2]);
            }

            // Unity's front faces wind clockwise seen from outside, the
            // reverse of the right-handed corner order above.
            mesh.Triangles.Add(start);
            mesh.Triangles.Add(start + 2);
            mesh.Triangles.Add(start + 1);
            mesh.Triangles.Add(start);
            mesh.Triangles.Add(start + 3);
            mesh.Triangles.Add(start + 2);
        }
    }
}
