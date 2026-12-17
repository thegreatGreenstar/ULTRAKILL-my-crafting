// SPDX-License-Identifier: MIT
// Section mesher tests: exposed faces only, borders culled, boxes kept.

using System;
using System.Collections.Generic;
using UKMC.Plugin.Core;
using UKMC.Protocol;

internal static class BlockMesherTests
{
    public static void Register(System.Action<string, System.Action> run)
    {
        run("one block draws six faces", OneBlockHasSixFaces);
        run("neighbours cull shared faces", NeighboursCullSharedFaces);
        run("a solid cube shows its surface", SolidCubeShowsSurface);
        run("air draws nothing", AirDrawsNothing);
        run("non-solid blocks draw nothing", NonSolidDrawsNothing);
        run("partial boxes keep every face", PartialBoxesKeepFaces);
        run("section borders cull against neighbours", BordersCullAgainstNeighbours);
        run("palette keeps the first definition", PaletteKeepsFirstDefinition);
    }

    private static BlockPalette Palette(params BlockDef[] defs)
    {
        var palette = new BlockPalette();
        foreach (BlockDef def in defs)
        {
            palette.Define(def);
        }

        return palette;
    }

    private static BlockDef Cube(uint id)
    {
        return new BlockDef
        {
            Id = id,
            Name = "minecraft:stone",
            Solid = true,
            Shape = BlockShape.Cube,
        };
    }

    private static Section WithBlocks(params int[] cells)
    {
        var data = new List<ushort>(new ushort[SectionMesher.Cells]);
        foreach (int index in cells)
        {
            data[index] = 1;
        }

        return new Section
        {
            WorldId = 1,
            Sx = 0,
            Sy = 0,
            Sz = 0,
            Data = new PaletteSectionData
            {
                Palette = new List<uint> { 0, 1 },
                Cells = data,
            },
        };
    }

    private static int At(int x, int y, int z)
    {
        return (y * 16 + z) * 16 + x;
    }

    private static void OneBlockHasSixFaces()
    {
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(At(3, 4, 5)),
            Palette(Cube(1)),
            (x, y, z) => false);
        Equal(12, mesh.TriangleCount, "triangles");
        Equal(24, mesh.Vertices.Count / 3, "vertices");
    }

    private static void NeighboursCullSharedFaces()
    {
        var solid = new HashSet<int> { At(0, 0, 0), At(1, 0, 0) };
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(At(0, 0, 0), At(1, 0, 0)),
            Palette(Cube(1)),
            (x, y, z) => solid.Contains(At(x, y, z)));
        Equal(20, mesh.TriangleCount, "two blocks share one culled face");
        Equal(40, mesh.Vertices.Count / 3, "vertices");
    }

    private static void SolidCubeShowsSurface()
    {
        var cells = new List<int>();
        var solid = new HashSet<int>();
        for (int y = 0; y < 2; y++)
        {
            for (int z = 0; z < 2; z++)
            {
                for (int x = 0; x < 2; x++)
                {
                    cells.Add(At(x, y, z));
                    solid.Add(At(x, y, z));
                }
            }
        }

        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(cells.ToArray()),
            Palette(Cube(1)),
            (x, y, z) => solid.Contains(At(x, y, z)));
        // A 2x2x2 cube has 6 sides of 4 faces: 24 quads.
        Equal(48, mesh.TriangleCount, "surface only");
    }

    private static void AirDrawsNothing()
    {
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(),
            Palette(Cube(1)),
            (x, y, z) => false);
        Equal(0, mesh.TriangleCount, "no triangles");
        Equal(0, mesh.Vertices.Count, "no vertices");
    }

    private static void NonSolidDrawsNothing()
    {
        var def = new BlockDef
        {
            Id = 1,
            Name = "minecraft:water",
            Solid = false,
            Shape = BlockShape.Empty,
        };
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(At(0, 0, 0)),
            Palette(def),
            (x, y, z) => false);
        Equal(0, mesh.TriangleCount, "no triangles");
    }

    private static void PartialBoxesKeepFaces()
    {
        var def = new BlockDef
        {
            Id = 1,
            Name = "minecraft:stone_slab",
            Solid = true,
            Shape = BlockShape.Slab,
            Boxes = new List<float[]> { new[] { 0f, 0f, 0f, 1f, 0.5f, 1f } },
        };
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(At(0, 0, 0)),
            Palette(def),
            (x, y, z) => true);
        Equal(12, mesh.TriangleCount, "a box keeps all six faces");
        float maxY = 0f;
        for (int i = 1; i < mesh.Vertices.Count; i += 3)
        {
            maxY = Math.Max(maxY, mesh.Vertices[i]);
        }

        Equal(0.5f, maxY, "the box is half a block tall");
    }

    private static void BordersCullAgainstNeighbours()
    {
        SectionMesh mesh = SectionMesher.Build(
            WithBlocks(At(15, 0, 0)),
            Palette(Cube(1)),
            (x, y, z) => x == 16 && y == 0 && z == 0);
        Equal(10, mesh.TriangleCount, "the border face is culled");
    }

    private static void PaletteKeepsFirstDefinition()
    {
        var palette = new BlockPalette();
        palette.Define(Cube(1));
        palette.Define(new BlockDef
        {
            Id = 1,
            Name = "minecraft:dirt",
            Solid = false,
            Shape = BlockShape.Empty,
        });
        Equal(true, palette.Get(1).Solid, "first definition wins");
        Equal(false, palette.Get(0).Solid, "air is never solid");
        Equal(1, palette.Count, "one entry");
        palette.Clear();
        Equal(0, palette.Count, "cleared");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
