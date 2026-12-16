// SPDX-License-Identifier: MIT
//! The kind 2 binary block section.
//!
//! Layout: `world_id u32`, `sx/sy/sz i32`, `kind u8`, `flags u8`,
//! `reserved u16`, then kind-specific data. Cell order is
//! `(local_y * 16 + local_z) * 16 + local_x`.

use std::collections::HashSet;

use crate::error::{ProtocolError, Result};

/// Fixed part of a section record.
pub const SECTION_HEADER_SIZE: usize = 20;
/// Cells in one 16x16x16 section.
pub const SECTION_CELLS: usize = 4096;
/// Maximum palette entries.
pub const MAX_PALETTE: usize = 256;
/// Bytes of the 4096 cell indices.
pub const SECTION_CELL_BYTES: usize = SECTION_CELLS * 2;

/// Section encoding kind.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SectionKind {
    Empty = 0,
    Uniform = 1,
    Palette = 2,
}

/// The block content of a section.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SectionData {
    /// All air.
    Empty,
    /// Every block has one id.
    Uniform { block_id: u32 },
    /// A palette and one index per cell.
    Palette { palette: Vec<u32>, cells: Vec<u16> },
}

/// One complete block section payload.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Section {
    pub world_id: u32,
    pub sx: i32,
    pub sy: i32,
    pub sz: i32,
    pub data: SectionData,
}

impl Section {
    pub fn kind(&self) -> SectionKind {
        match self.data {
            SectionData::Empty => SectionKind::Empty,
            SectionData::Uniform { .. } => SectionKind::Uniform,
            SectionData::Palette { .. } => SectionKind::Palette,
        }
    }

    /// Decode one kind 2 payload.
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < SECTION_HEADER_SIZE {
            return Err(ProtocolError::bad_message(format!(
                "section is {} bytes, fixed header is {SECTION_HEADER_SIZE}",
                bytes.len()
            )));
        }
        let world_id = u32::from_le_bytes(bytes[0..4].try_into().unwrap());
        if world_id == 0 {
            return Err(ProtocolError::bad_message(
                "section.world_id: must be nonzero",
            ));
        }
        let sx = i32::from_le_bytes(bytes[4..8].try_into().unwrap());
        let sy = i32::from_le_bytes(bytes[8..12].try_into().unwrap());
        let sz = i32::from_le_bytes(bytes[12..16].try_into().unwrap());
        let kind = bytes[16];
        if bytes[17] != 0 {
            return Err(ProtocolError::bad_message(format!(
                "section.flags: {}, expected 0",
                bytes[17]
            )));
        }
        let reserved = u16::from_le_bytes(bytes[18..20].try_into().unwrap());
        if reserved != 0 {
            return Err(ProtocolError::bad_message(format!(
                "section.reserved: {reserved}, expected 0"
            )));
        }
        let data = match kind {
            0 => {
                if bytes.len() != SECTION_HEADER_SIZE {
                    return Err(ProtocolError::bad_message(format!(
                        "empty section is {} bytes, expected {SECTION_HEADER_SIZE}",
                        bytes.len()
                    )));
                }
                SectionData::Empty
            }
            1 => {
                if bytes.len() != SECTION_HEADER_SIZE + 4 {
                    return Err(ProtocolError::bad_message(format!(
                        "uniform section is {} bytes, expected {}",
                        bytes.len(),
                        SECTION_HEADER_SIZE + 4
                    )));
                }
                let block_id = u32::from_le_bytes(bytes[20..24].try_into().unwrap());
                if block_id == 0 {
                    return Err(ProtocolError::bad_message(
                        "section.block_id: must be nonzero",
                    ));
                }
                SectionData::Uniform { block_id }
            }
            2 => {
                if bytes.len() < 24 + 4 + SECTION_CELL_BYTES {
                    return Err(ProtocolError::bad_message(format!(
                        "palette section is {} bytes, minimum is {}",
                        bytes.len(),
                        24 + 4 + SECTION_CELL_BYTES
                    )));
                }
                let palette_count = u16::from_le_bytes(bytes[20..22].try_into().unwrap()) as usize;
                if !(1..=MAX_PALETTE).contains(&palette_count) {
                    return Err(ProtocolError::bad_message(format!(
                        "section.palette_count: {palette_count}, expected 1..={MAX_PALETTE}"
                    )));
                }
                let palette_reserved = u16::from_le_bytes(bytes[22..24].try_into().unwrap());
                if palette_reserved != 0 {
                    return Err(ProtocolError::bad_message(
                        "section.palette_reserved: expected 0",
                    ));
                }
                let expected = 24 + 4 * palette_count + SECTION_CELL_BYTES;
                if bytes.len() != expected {
                    return Err(ProtocolError::bad_message(format!(
                        "palette section is {} bytes, expected {expected} for {palette_count} entries",
                        bytes.len()
                    )));
                }
                let mut palette = Vec::with_capacity(palette_count);
                let mut seen = HashSet::new();
                for index in 0..palette_count {
                    let start = 24 + 4 * index;
                    let block_id = u32::from_le_bytes(bytes[start..start + 4].try_into().unwrap());
                    if block_id == 0 {
                        return Err(ProtocolError::bad_message(format!(
                            "section.palette[{index}]: must be nonzero"
                        )));
                    }
                    if !seen.insert(block_id) {
                        return Err(ProtocolError::bad_message(format!(
                            "section.palette[{index}]: duplicate block id {block_id}"
                        )));
                    }
                    palette.push(block_id);
                }
                let cells_start = 24 + 4 * palette_count;
                let mut cells = Vec::with_capacity(SECTION_CELLS);
                for index in 0..SECTION_CELLS {
                    let start = cells_start + 2 * index;
                    let cell = u16::from_le_bytes(bytes[start..start + 2].try_into().unwrap());
                    if usize::from(cell) >= palette_count {
                        return Err(ProtocolError::bad_message(format!(
                            "section.cells[{index}]: {cell} is not below palette_count {palette_count}"
                        )));
                    }
                    cells.push(cell);
                }
                SectionData::Palette { palette, cells }
            }
            other => {
                return Err(ProtocolError::bad_message(format!(
                    "section.kind: {other} is not 0, 1 or 2"
                )));
            }
        };
        Ok(Self {
            world_id,
            sx,
            sy,
            sz,
            data,
        })
    }

    /// Encode one kind 2 payload after validating it.
    pub fn encode(&self) -> Result<Vec<u8>> {
        self.validate()?;
        let mut bytes = Vec::new();
        bytes.extend_from_slice(&self.world_id.to_le_bytes());
        bytes.extend_from_slice(&self.sx.to_le_bytes());
        bytes.extend_from_slice(&self.sy.to_le_bytes());
        bytes.extend_from_slice(&self.sz.to_le_bytes());
        bytes.push(self.kind() as u8);
        bytes.push(0);
        bytes.extend_from_slice(&0u16.to_le_bytes());
        match &self.data {
            SectionData::Empty => {}
            SectionData::Uniform { block_id } => {
                bytes.extend_from_slice(&block_id.to_le_bytes());
            }
            SectionData::Palette { palette, cells } => {
                bytes.extend_from_slice(&(palette.len() as u16).to_le_bytes());
                bytes.extend_from_slice(&0u16.to_le_bytes());
                for block_id in palette {
                    bytes.extend_from_slice(&block_id.to_le_bytes());
                }
                for cell in cells {
                    bytes.extend_from_slice(&cell.to_le_bytes());
                }
            }
        }
        Ok(bytes)
    }

    pub fn validate(&self) -> Result<()> {
        if self.world_id == 0 {
            return Err(ProtocolError::bad_message(
                "section.world_id: must be nonzero",
            ));
        }
        match &self.data {
            SectionData::Empty => Ok(()),
            SectionData::Uniform { block_id } => {
                if *block_id == 0 {
                    Err(ProtocolError::bad_message(
                        "section.block_id: must be nonzero",
                    ))
                } else {
                    Ok(())
                }
            }
            SectionData::Palette { palette, cells } => {
                if !(1..=MAX_PALETTE).contains(&palette.len()) {
                    return Err(ProtocolError::bad_message(format!(
                        "section.palette: {} entries, expected 1..={MAX_PALETTE}",
                        palette.len()
                    )));
                }
                let mut seen = HashSet::new();
                for (index, block_id) in palette.iter().enumerate() {
                    if *block_id == 0 {
                        return Err(ProtocolError::bad_message(format!(
                            "section.palette[{index}]: must be nonzero"
                        )));
                    }
                    if !seen.insert(*block_id) {
                        return Err(ProtocolError::bad_message(format!(
                            "section.palette[{index}]: duplicate block id {block_id}"
                        )));
                    }
                }
                if cells.len() != SECTION_CELLS {
                    return Err(ProtocolError::bad_message(format!(
                        "section.cells: {} entries, expected {SECTION_CELLS}",
                        cells.len()
                    )));
                }
                for (index, cell) in cells.iter().enumerate() {
                    if usize::from(*cell) >= palette.len() {
                        return Err(ProtocolError::bad_message(format!(
                            "section.cells[{index}]: {cell} is not below palette length {}",
                            palette.len()
                        )));
                    }
                }
                Ok(())
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;

    fn empty() -> Section {
        Section {
            world_id: 1,
            sx: -1,
            sy: 2,
            sz: -3,
            data: SectionData::Empty,
        }
    }

    fn palette() -> Section {
        Section {
            world_id: 9,
            sx: 0,
            sy: 0,
            sz: 0,
            data: SectionData::Palette {
                palette: vec![3, 5],
                cells: (0..SECTION_CELLS).map(|index| (index % 2) as u16).collect(),
            },
        }
    }

    #[test]
    fn empty_round_trips_to_twenty_bytes() {
        let section = empty();
        let bytes = section.encode().unwrap();
        assert_eq!(bytes.len(), 20);
        assert_eq!(Section::decode(&bytes).unwrap(), section);
    }

    #[test]
    fn uniform_round_trips_to_twenty_four_bytes() {
        let section = Section {
            data: SectionData::Uniform { block_id: 7 },
            ..empty()
        };
        let bytes = section.encode().unwrap();
        assert_eq!(bytes.len(), 24);
        assert_eq!(Section::decode(&bytes).unwrap(), section);
    }

    #[test]
    fn palette_round_trips() {
        let section = palette();
        let bytes = section.encode().unwrap();
        assert_eq!(bytes.len(), 24 + 4 * 2 + 8192);
        assert_eq!(Section::decode(&bytes).unwrap(), section);
    }

    #[test]
    fn rejects_bad_palette_and_lengths() {
        let section = palette();
        let mut bytes = section.encode().unwrap();
        bytes[24] = 0; // first palette entry
        assert_eq!(
            Section::decode(&bytes).unwrap_err().code(),
            ErrorCode::BadMessage
        );

        let mut bytes = section.encode().unwrap();
        bytes[20] = 3; // palette count above entries
        assert_eq!(
            Section::decode(&bytes).unwrap_err().code(),
            ErrorCode::BadMessage
        );

        let section = empty();
        let mut bytes = section.encode().unwrap();
        bytes.push(0);
        assert_eq!(
            Section::decode(&bytes).unwrap_err().code(),
            ErrorCode::BadMessage
        );
    }

    #[test]
    fn rejects_nonzero_flags_and_reserved() {
        for index in [17, 18] {
            let mut bytes = empty().encode().unwrap();
            bytes[index] = 1;
            assert_eq!(
                Section::decode(&bytes).unwrap_err().code(),
                ErrorCode::BadMessage
            );
        }
    }

    #[test]
    fn rejects_cell_above_palette() {
        let mut section = palette();
        if let SectionData::Palette { cells, .. } = &mut section.data {
            cells[0] = 2;
        }
        assert_eq!(
            section.validate().unwrap_err().code(),
            ErrorCode::BadMessage
        );
    }
}
