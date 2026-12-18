// SPDX-License-Identifier: MIT
// Block world tests: world scoping, unloads, nearest-first mesh order,
// border culling across cached sections, and the mirrored anchor.

using System;
using System.Collections.Generic;
using UKMC.Plugin.Core;
using UKMC.Protocol;

internal static class BlockWorldTests
{
    public static void Register(System.Action<string, System.Action> run)
    {
        run("block world keeps only the current world", KeepsOnlyCurrentWorld);
        run("a new world clears the old sections", NewWorldClears);
        run("closing the world clears it", CloseClears);
        run("unload removes and reports a section", UnloadRemoves);
        run("nearest section is meshed first", NearestFirst);
        run("border faces cull against a cached neighbour", BorderCullsAgainstNeighbour);
        run("a missing neighbour draws the border face", MissingNeighbourDraws);
        run("anchor maps blocks with a mirrored x", AnchorMapsMirrored);
        run("anchor map and unmap round-trip", AnchorRoundTrips);
        run("a block mark reads the section", MarkReadsSections);
        run("solid at position follows the anchor", SolidAtPositionFollowsTheAnchor);
        run("surface above scans the block column", SurfaceAboveScansTheColumn);
        run("a teleport resets the anchor once", TeleportResetsAnchor);
        run("player rotation is kept with the position", KeepsPlayerRotation);
        run("mark all pending re-queues drained sections", MarkAllPendingRequeues);
        run("unloading a neighbour re-queues its adjacent section", UnloadRequeuesNeighbour);
        run("target ultrakill fps paces against horizon render rate", TargetUltrakillFpsPaces);
    }

    private static void AnchorRoundTrips()
    {
        var anchor = new BlockAnchor();
        anchor.Set(1, new double[] { 10.0, 64.0, -3.0 }, new[] { -2f, 5f, 7f });
        float x, y, z;
        anchor.Map(12, 70, 0, out x, out y, out z);
        double bx, by, bz;
        anchor.Unmap(x, y, z, out bx, out by, out bz);
        Equal(12.0, bx, "x");
        Equal(70.0, by, "y");
        Equal(0.0, bz, "z");
    }

    private static void KeepsPlayerRotation()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        Equal(null, world.PlayerRot, "none before a message");
        world.MovePlayer(PlayerAt(0, 64, 0));
        world.MovePlayer(new Player
        {
            WorldId = 1,
            Pos = new double[] { 0, 64, 0 },
            Rot = new float[] { 90f, -10f },
            SkyLight = 1f,
        });
        Equal(90f, world.PlayerRot[0], "yaw");
        Equal(-10f, world.PlayerRot[1], "pitch");
    }

    private static Player PlayerAt(double x, double y, double z)
    {
        return new Player
        {
            WorldId = 1,
            Pos = new double[] { x, y, z },
            Rot = new float[] { 0, 0 },
            SkyLight = 1f,
        };
    }

    private static void TeleportResetsAnchor()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.MovePlayer(PlayerAt(0, 64, 0));
        Equal(false, world.TakeAnchorReset(), "no jump yet");
        world.MovePlayer(PlayerAt(1, 64, 0));
        Equal(false, world.TakeAnchorReset(), "a small move is not a jump");
        world.MovePlayer(PlayerAt(1, 64, 200));
        Equal(true, world.TakeAnchorReset(), "a teleport resets the anchor");
        Equal(false, world.TakeAnchorReset(), "only once");
    }

    private static World World(uint id)
    {
        return new World
        {
            Id = id,
            Dimension = "minecraft:overworld",
            MinY = -64,
            MaxY = 320,
            At = new double[] { 0, 64, 0 },
        };
    }

    private static byte[] UniformWorld(uint worldId, int x, int y, int z, uint blockId)
    {
        return new Section
        {
            WorldId = worldId,
            Sx = x,
            Sy = y,
            Sz = z,
            Data = new UniformSectionData { BlockId = blockId },
        }.Encode();
    }

    private static int At(int x, int y, int z)
    {
        return (y * 16 + z) * 16 + x;
    }

    private static void MarkReadsSections()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.Define(new BlockDef { Id = 1, Name = "minecraft:stone", Solid = true, Shape = BlockShape.Cube });
        Equal(true, world.AddSection(UniformWorld(1, 0, 0, 0, 1)), "section accepted");
        Equal('#', world.Mark(0, 0, 0), "a full block");
        Equal('#', world.Mark(15, 15, 15), "the far corner of the section");
        Equal('?', world.Mark(0, 16, 0), "an unloaded section is unknown");
    }

    private static void SolidAtPositionFollowsTheAnchor()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        var anchor = new BlockAnchor();
        anchor.Set(1, new double[] { 10.0, 6.0, 3.0 }, new[] { -2f, 5f, 7f });
        world.Define(new BlockDef { Id = 1, Name = "minecraft:stone", Solid = true, Shape = BlockShape.Cube });
        Equal(true, world.AddSection(UniformWorld(1, 0, 0, 0, 1)), "section accepted");
        // The anchor's own block maps to V1's position.
        Equal(true, world.SolidAtPosition(anchor, -2f, 5f, 7f), "the anchor block is solid");
        // Ten blocks up is an unloaded section, so nothing is there.
        Equal(false, world.SolidAtPosition(anchor, -2f, 25f, 7f), "unloaded is not solid");
    }

    private static void SurfaceAboveScansTheColumn()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        var anchor = new BlockAnchor();
        anchor.Set(1, new double[] { 10.0, 6.0, 3.0 }, new[] { -2f, 5f, 7f });
        world.Define(new BlockDef { Id = 1, Name = "minecraft:stone", Solid = true, Shape = BlockShape.Cube });
        Equal(true, world.AddSection(UniformWorld(1, 0, 0, 0, 1)), "section accepted");
        float surface;
        // The section is solid through block y 15; block y 16 is unloaded.
        Equal(true, world.TrySurfaceAbove(anchor, -2f, 5f, 7f, 32f, out surface), "found");
        Equal(25f, surface, "two units per block, ten blocks above y 5");
        Equal(false, world.TrySurfaceAbove(anchor, -2f, 5f, 7f, 2f, out surface), "a one block limit stays inside");
    }

    private static void KeepsOnlyCurrentWorld()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        Equal(true, world.AddSection(UniformWorld(1, 0, 0, 0, 0)), "current world accepted");
        Equal(false, world.AddSection(UniformWorld(2, 1, 0, 0, 0)), "other world ignored");
        Equal(1, world.Count, "one section");
    }

    private static void NewWorldClears()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.AddSection(UniformWorld(1, 0, 0, 0, 0));
        world.Open(World(2));
        Equal(0, world.Count, "cleared");
        SectionKey key;
        SectionMesh mesh;
        Equal(false, world.TryTakeNearest(out key, out mesh), "nothing pending");
    }

    private static void CloseClears()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.AddSection(UniformWorld(1, 0, 0, 0, 0));
        world.Close(new WorldClose { Id = 1 });
        Equal(0u, world.WorldId, "no world");
        Equal(0, world.Count, "cleared");
        world.Open(World(2));
        Equal(false, world.AddSection(UniformWorld(1, 0, 0, 0, 0)), "old world id stays dead");
    }

    private static void UnloadRemoves()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.AddSection(UniformWorld(1, 3, 0, -2, 0));
        world.Unload(new SectionUnload
        {
            WorldId = 1,
            Sections = new List<int[]> { new[] { 3, 0, -2 } },
        });
        Equal(0, world.Count, "removed");
        List<SectionKey> removed = world.TakeRemoved();
        Equal(1, removed.Count, "reported once");
        Equal(new SectionKey(3, 0, -2), removed[0], "reported key");
        Equal(0, world.TakeRemoved().Count, "not reported twice");
    }

    private static void NearestFirst()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.MovePlayer(new Player
        {
            WorldId = 1,
            Pos = new double[] { 0, 64, 0 },
            Rot = new float[] { 0, 0 },
            SkyLight = 1f,
        });
        world.AddSection(UniformWorld(1, 2, 0, 0, 0));
        world.AddSection(UniformWorld(1, 0, 0, 0, 0));
        SectionKey key;
        SectionMesh mesh;
        Equal(true, world.TryTakeNearest(out key, out mesh), "first");
        Equal(new SectionKey(0, 0, 0), key, "nearest first");
        Equal(true, world.TryTakeNearest(out key, out mesh), "second");
        Equal(new SectionKey(2, 0, 0), key, "farther second");
        Equal(false, world.TryTakeNearest(out key, out mesh), "empty");
    }

    private static void BorderCullsAgainstNeighbour()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.Define(new BlockDef
        {
            Id = 1,
            Name = "minecraft:stone",
            Solid = true,
            Shape = BlockShape.Cube,
        });
        var cells = new List<ushort>(new ushort[SectionMesher.Cells]);
        cells[At(15, 0, 0)] = 1;
        byte[] here = new Section
        {
            WorldId = 1,
            Sx = 0,
            Sy = 0,
            Sz = 0,
            Data = new PaletteSectionData
            {
                Palette = new List<uint> { 0, 1 },
                Cells = cells,
            },
        }.Encode();
        var neighbourCells = new List<ushort>(new ushort[SectionMesher.Cells]);
        neighbourCells[At(0, 0, 0)] = 1;
        byte[] neighbour = new Section
        {
            WorldId = 1,
            Sx = 1,
            Sy = 0,
            Sz = 0,
            Data = new PaletteSectionData
            {
                Palette = new List<uint> { 0, 1 },
                Cells = neighbourCells,
            },
        }.Encode();

        world.AddSection(here);
        world.AddSection(neighbour);
        SectionKey key;
        SectionMesh mesh;
        Equal(true, world.TryTakeNearest(out key, out mesh), "first");
        Equal(new SectionKey(0, 0, 0), key, "nearest is ours");
        Equal(10, mesh.TriangleCount, "the border face is culled by the neighbour section");
    }

    private static void MissingNeighbourDraws()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.Define(new BlockDef
        {
            Id = 1,
            Name = "minecraft:stone",
            Solid = true,
            Shape = BlockShape.Cube,
        });
        var cells = new List<ushort>(new ushort[SectionMesher.Cells]);
        cells[At(15, 0, 0)] = 1;
        world.AddSection(new Section
        {
            WorldId = 1,
            Sx = 0,
            Sy = 0,
            Sz = 0,
            Data = new PaletteSectionData
            {
                Palette = new List<uint> { 0, 1 },
                Cells = cells,
            },
        }.Encode());
        SectionKey key;
        SectionMesh mesh;
        Equal(true, world.TryTakeNearest(out key, out mesh), "meshed");
        Equal(12, mesh.TriangleCount, "all six faces when the neighbour is unknown");
    }

    private static void AnchorMapsMirrored()
    {
        var anchor = new BlockAnchor();
        anchor.Set(7, new double[] { 10, 64, -5 }, new float[] { 100, 40, 200 });
        float x, y, z;
        anchor.Map(10, 64, -5, out x, out y, out z);
        Equal(100f, x, "anchor x");
        Equal(40f, y, "anchor y");
        Equal(200f, z, "anchor z");
        anchor.Map(11, 64, -5, out x, out y, out z);
        Equal(98f, x, "one block east is two units west");
        anchor.Map(10, 65, -5, out x, out y, out z);
        Equal(42f, y, "one block up is two units up");
        anchor.Map(10, 64, -4, out x, out y, out z);
        Equal(202f, z, "z keeps its direction");
        anchor.Clear();
        Equal(false, anchor.IsSet, "cleared");
    }

    private static void MarkAllPendingRequeues()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.Define(new BlockDef { Id = 1, Name = "minecraft:stone", Solid = true, Shape = BlockShape.Cube });
        world.AddSection(UniformWorld(1, 0, 0, 0, 1));
        SectionKey key;
        SectionMesh mesh;
        Equal(true, world.TryTakeNearest(out key, out mesh), "drained once");
        Equal(0, world.PendingCount, "none pending after drain");

        world.MarkAllPending();
        Equal(1, world.PendingCount, "cached section re-queued after scene load");
        Equal(true, world.TryTakeNearest(out key, out mesh), "drained again");
        Equal(new SectionKey(0, 0, 0), key, "same section returned");

        world.MarkMissingPending(new HashSet<SectionKey> { new SectionKey(0, 0, 0) });
        Equal(0, world.PendingCount, "already live section not re-queued");
        world.MarkMissingPending(new HashSet<SectionKey>());
        Equal(1, world.PendingCount, "missing section re-queued");
    }

    private static void UnloadRequeuesNeighbour()
    {
        var world = new BlockWorld();
        world.Open(World(1));
        world.Define(new BlockDef { Id = 1, Name = "minecraft:stone", Solid = true, Shape = BlockShape.Cube });
        world.AddSection(UniformWorld(1, 0, 0, 0, 1));
        world.AddSection(UniformWorld(1, 1, 0, 0, 1));
        SectionKey key;
        SectionMesh mesh;
        while (world.TryTakeNearest(out key, out mesh))
        {
        }

        Equal(0, world.PendingCount, "both drained");
        world.Unload(new SectionUnload
        {
            WorldId = 1,
            Sections = new List<int[]> { new[] { 1, 0, 0 } },
        });
        Equal(true, world.IsPending(new SectionKey(0, 0, 0)), "adjacent section re-queued on unload");
    }

    private static void TargetUltrakillFpsPaces()
    {
        Equal(60, BlockWorld.TargetUltrakillFps(0), "unknown defaults to 60");
        Equal(20, BlockWorld.TargetUltrakillFps(12), "very low floors at 20");
        Equal(45, BlockWorld.TargetUltrakillFps(45), "below 60 matches horizon");
        Equal(60, BlockWorld.TargetUltrakillFps(60), "60 stays at 60");
        Equal(90, BlockWorld.TargetUltrakillFps(90), "90 rounds 75% to 90");
        Equal(75, BlockWorld.TargetUltrakillFps(120), "120 uses 75 exception");
        Equal(90, BlockWorld.TargetUltrakillFps(144), "144 uses 90 exception");
        Equal(90, BlockWorld.TargetUltrakillFps(148), "148 matches 144 band");
        Equal(135, BlockWorld.TargetUltrakillFps(180), "180 scales to 135");
        Equal(180, BlockWorld.TargetUltrakillFps(240), "240 scales to 180");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }
}
