// SPDX-License-Identifier: MIT
// The kind 2 binary block section.
//
// Layout: `world_id u32`, `sx/sy/sz i32`, `kind u8`, `flags u8`,
// `reserved u16`, then kind-specific data. Cell order is
// `(local_y * 16 + local_z) * 16 + local_x`.

using System.Collections.Generic;

namespace UKMC.Protocol
{
    /// <summary>Fixed part of a section record.</summary>
    public static class SectionConstants
    {
        public const int SectionHeaderSize = 20;

        /// <summary>Cells in one 16x16x16 section.</summary>
        public const int SectionCells = 4096;

        /// <summary>Maximum palette entries.</summary>
        public const int MaxPalette = 256;

        /// <summary>Bytes of the 4096 cell indices.</summary>
        public const int SectionCellBytes = SectionCells * 2;
    }

    /// <summary>Section encoding kind.</summary>
    public enum SectionKind : byte
    {
        Empty = 0,
        Uniform = 1,
        Palette = 2,
    }

    /// <summary>The block content of a section.</summary>
    public abstract class SectionData
    {
        public abstract SectionKind Kind { get; }

        internal abstract void Validate();

        internal abstract void Write(List<byte> bytes);
    }

    /// <summary>All air.</summary>
    public sealed class EmptySectionData : SectionData
    {
        public override SectionKind Kind
        {
            get { return SectionKind.Empty; }
        }

        internal override void Validate()
        {
        }

        internal override void Write(List<byte> bytes)
        {
        }
    }

    /// <summary>Every block has one id.</summary>
    public sealed class UniformSectionData : SectionData
    {
        public uint BlockId { get; set; }

        public override SectionKind Kind
        {
            get { return SectionKind.Uniform; }
        }

        internal override void Validate()
        {
            if (BlockId == 0)
            {
                throw ProtocolException.BadMessage("section.block_id: must be nonzero");
            }
        }

        internal override void Write(List<byte> bytes)
        {
            Binary.PutU32(bytes, BlockId);
        }
    }

    /// <summary>A palette and one index per cell.</summary>
    public sealed class PaletteSectionData : SectionData
    {
        public List<uint> Palette { get; set; }

        public List<ushort> Cells { get; set; }

        public override SectionKind Kind
        {
            get { return SectionKind.Palette; }
        }

        internal override void Validate()
        {
            if (Palette.Count < 1 || Palette.Count > SectionConstants.MaxPalette)
            {
                throw ProtocolException.BadMessage(
                    "section.palette: " + Palette.Count + " entries, expected 1..="
                    + SectionConstants.MaxPalette);
            }
            var seen = new HashSet<uint>();
            for (int index = 0; index < Palette.Count; index++)
            {
                uint blockId = Palette[index];
                if (blockId == 0)
                {
                    throw ProtocolException.BadMessage(
                        "section.palette[" + index + "]: must be nonzero");
                }
                if (!seen.Add(blockId))
                {
                    throw ProtocolException.BadMessage(
                        "section.palette[" + index + "]: duplicate block id " + blockId);
                }
            }
            if (Cells.Count != SectionConstants.SectionCells)
            {
                throw ProtocolException.BadMessage(
                    "section.cells: " + Cells.Count + " entries, expected "
                    + SectionConstants.SectionCells);
            }
            for (int index = 0; index < Cells.Count; index++)
            {
                if (Cells[index] >= Palette.Count)
                {
                    throw ProtocolException.BadMessage(
                        "section.cells[" + index + "]: " + Cells[index]
                        + " is not below palette length " + Palette.Count);
                }
            }
        }

        internal override void Write(List<byte> bytes)
        {
            Binary.PutU16(bytes, (ushort)Palette.Count);
            Binary.PutU16(bytes, 0);
            foreach (uint blockId in Palette)
            {
                Binary.PutU32(bytes, blockId);
            }
            foreach (ushort cell in Cells)
            {
                Binary.PutU16(bytes, cell);
            }
        }
    }

    /// <summary>One complete block section payload.</summary>
    public sealed class Section
    {
        public uint WorldId { get; set; }

        public int Sx { get; set; }

        public int Sy { get; set; }

        public int Sz { get; set; }

        public SectionData Data { get; set; }

        /// <summary>Decode one kind 2 payload.</summary>
        public static Section Decode(byte[] bytes)
        {
            if (bytes.Length < SectionConstants.SectionHeaderSize)
            {
                throw ProtocolException.BadMessage(
                    "section is " + bytes.Length + " bytes, fixed header is "
                    + SectionConstants.SectionHeaderSize);
            }
            var section = new Section();
            section.WorldId = Binary.U32At(bytes, 0);
            if (section.WorldId == 0)
            {
                throw ProtocolException.BadMessage("section.world_id: must be nonzero");
            }
            section.Sx = (int)Binary.U32At(bytes, 4);
            section.Sy = (int)Binary.U32At(bytes, 8);
            section.Sz = (int)Binary.U32At(bytes, 12);
            byte kind = bytes[16];
            if (bytes[17] != 0)
            {
                throw ProtocolException.BadMessage(
                    "section.flags: " + bytes[17] + ", expected 0");
            }
            ushort reserved = Binary.U16At(bytes, 18);
            if (reserved != 0)
            {
                throw ProtocolException.BadMessage(
                    "section.reserved: " + reserved + ", expected 0");
            }
            switch (kind)
            {
                case 0:
                    if (bytes.Length != SectionConstants.SectionHeaderSize)
                    {
                        throw ProtocolException.BadMessage(
                            "empty section is " + bytes.Length + " bytes, expected "
                            + SectionConstants.SectionHeaderSize);
                    }
                    section.Data = new EmptySectionData();
                    break;
                case 1:
                    if (bytes.Length != SectionConstants.SectionHeaderSize + 4)
                    {
                        throw ProtocolException.BadMessage(
                            "uniform section is " + bytes.Length + " bytes, expected "
                            + (SectionConstants.SectionHeaderSize + 4));
                    }
                    uint blockId = Binary.U32At(bytes, 20);
                    if (blockId == 0)
                    {
                        throw ProtocolException.BadMessage(
                            "section.block_id: must be nonzero");
                    }
                    section.Data = new UniformSectionData { BlockId = blockId };
                    break;
                case 2:
                    int minimum = 24 + 4 + SectionConstants.SectionCellBytes;
                    if (bytes.Length < minimum)
                    {
                        throw ProtocolException.BadMessage(
                            "palette section is " + bytes.Length
                            + " bytes, minimum is " + minimum);
                    }
                    int paletteCount = Binary.U16At(bytes, 20);
                    if (paletteCount < 1 || paletteCount > SectionConstants.MaxPalette)
                    {
                        throw ProtocolException.BadMessage(
                            "section.palette_count: " + paletteCount
                            + ", expected 1..=" + SectionConstants.MaxPalette);
                    }
                    ushort paletteReserved = Binary.U16At(bytes, 22);
                    if (paletteReserved != 0)
                    {
                        throw ProtocolException.BadMessage(
                            "section.palette_reserved: expected 0");
                    }
                    int expected = 24 + 4 * paletteCount + SectionConstants.SectionCellBytes;
                    if (bytes.Length != expected)
                    {
                        throw ProtocolException.BadMessage(
                            "palette section is " + bytes.Length + " bytes, expected "
                            + expected + " for " + paletteCount + " entries");
                    }
                    var palette = new List<uint>();
                    var seen = new HashSet<uint>();
                    for (int index = 0; index < paletteCount; index++)
                    {
                        int start = 24 + 4 * index;
                        uint paletteId = Binary.U32At(bytes, start);
                        if (paletteId == 0)
                        {
                            throw ProtocolException.BadMessage(
                                "section.palette[" + index + "]: must be nonzero");
                        }
                        if (!seen.Add(paletteId))
                        {
                            throw ProtocolException.BadMessage(
                                "section.palette[" + index + "]: duplicate block id "
                                + paletteId);
                        }
                        palette.Add(paletteId);
                    }
                    int cellsStart = 24 + 4 * paletteCount;
                    var cells = new List<ushort>();
                    for (int index = 0; index < SectionConstants.SectionCells; index++)
                    {
                        int start = cellsStart + 2 * index;
                        ushort cell = Binary.U16At(bytes, start);
                        if (cell >= paletteCount)
                        {
                            throw ProtocolException.BadMessage(
                                "section.cells[" + index + "]: " + cell
                                + " is not below palette_count " + paletteCount);
                        }
                        cells.Add(cell);
                    }
                    section.Data = new PaletteSectionData
                    {
                        Palette = palette,
                        Cells = cells,
                    };
                    break;
                default:
                    throw ProtocolException.BadMessage(
                        "section.kind: " + kind + " is not 0, 1 or 2");
            }
            return section;
        }

        /// <summary>Encode one kind 2 payload after validating it.</summary>
        public byte[] Encode()
        {
            Validate();
            var bytes = new List<byte>();
            Binary.PutU32(bytes, WorldId);
            Binary.PutU32(bytes, (uint)Sx);
            Binary.PutU32(bytes, (uint)Sy);
            Binary.PutU32(bytes, (uint)Sz);
            bytes.Add((byte)Data.Kind);
            bytes.Add(0);
            Binary.PutU16(bytes, 0);
            Data.Write(bytes);
            return bytes.ToArray();
        }

        public void Validate()
        {
            if (WorldId == 0)
            {
                throw ProtocolException.BadMessage("section.world_id: must be nonzero");
            }
            Data.Validate();
        }
    }
}
