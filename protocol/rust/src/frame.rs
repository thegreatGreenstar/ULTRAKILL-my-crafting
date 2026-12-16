// SPDX-License-Identifier: MIT
//! Frame transport structures: the segment header, the exchange mailbox, the
//! slot header and the plane descriptors.
//!
//! All fields are little-endian. Offsets in a plane descriptor are relative to
//! the start of the slot, not the segment.

use crate::error::{ProtocolError, Result};

/// ASCII `UKMCSEG1`.
pub const SEGMENT_MAGIC: [u8; 8] = *b"UKMCSEG1";
/// Segment header size in bytes.
pub const SEGMENT_HEADER_SIZE: usize = 64;
/// Offset of the 32-bit mailbox word.
pub const MAILBOX_OFFSET: usize = 64;
/// Offset of slot 0.
pub const SLOT_0_OFFSET: usize = 128;
/// Number of slots in the exchange mailbox.
pub const SLOT_COUNT: u32 = 3;
/// Size of one slot's frame header.
pub const SLOT_HEADER_SIZE: u32 = 128;
/// Little-endian marker `0x01020304`.
pub const ENDIAN_MARKER: u32 = 0x0102_0304;
/// Segment layout version.
pub const LAYOUT_VERSION: u32 = 1;
/// ASCII `UKMCFR01`.
pub const FRAME_MAGIC: [u8; 8] = *b"UKMCFR01";
/// Frame header size in bytes.
pub const FRAME_HEADER_SIZE: usize = 128;
/// Size of one plane descriptor.
pub const PLANE_DESCRIPTOR_SIZE: usize = 32;
/// Maximum bytes for one plane.
pub const MAX_PLANE_BYTES: u32 = 4_194_304;
/// Maximum width or height of one plane.
pub const MAX_PLANE_DIMENSION: u32 = 1024;
/// Maximum number of planes in one frame.
pub const MAX_PLANES: u8 = 3;
/// Minimum slot stride: `align_up(128 + 4, 64)`, one 1x1 RGBA plane.
pub const MIN_SLOT_STRIDE: u32 = 192;
/// Size of the mailbox word in bytes.
pub const MAILBOX_WORD_SIZE: usize = 4;
/// Maximum slot stride: `align_up(128 + 4 MiB, 64)`.
pub const MAX_SLOT_STRIDE: u32 = (SLOT_HEADER_SIZE + MAX_PLANE_BYTES).div_ceil(64) * 64;
/// Maximum segment size: `128 + 3 * MAX_SLOT_STRIDE`.
pub const MAX_SEGMENT_SIZE: u64 = SLOT_0_OFFSET as u64 + 3 * MAX_SLOT_STRIDE as u64;

fn u16_at(bytes: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes([bytes[offset], bytes[offset + 1]])
}

fn u32_at(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes([
        bytes[offset],
        bytes[offset + 1],
        bytes[offset + 2],
        bytes[offset + 3],
    ])
}

fn u64_at(bytes: &[u8], offset: usize) -> u64 {
    u64::from_le_bytes([
        bytes[offset],
        bytes[offset + 1],
        bytes[offset + 2],
        bytes[offset + 3],
        bytes[offset + 4],
        bytes[offset + 5],
        bytes[offset + 6],
        bytes[offset + 7],
    ])
}

fn put_u16(bytes: &mut [u8], offset: usize, value: u16) {
    bytes[offset..offset + 2].copy_from_slice(&value.to_le_bytes());
}

fn put_u32(bytes: &mut [u8], offset: usize, value: u32) {
    bytes[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

fn put_u64(bytes: &mut [u8], offset: usize, value: u64) {
    bytes[offset..offset + 8].copy_from_slice(&value.to_le_bytes());
}

/// Round a byte count up to a multiple of 4.
pub fn align4(value: u32) -> u32 {
    (value + 3) & !3
}

/// Round a byte count up to a multiple of `multiple`.
pub fn align_up(value: u32, multiple: u32) -> u32 {
    value.div_ceil(multiple) * multiple
}

/// The 64-byte header at the start of the frame segment.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SegmentHeader {
    pub version: u16,
    pub header_size: u16,
    pub endian_marker: u32,
    pub layout_version: u32,
    pub slot_count: u32,
    pub slot_header_size: u32,
    pub slot_stride: u32,
    pub segment_size: u64,
    pub session_id: [u8; 16],
    pub reserved: u64,
}

impl SegmentHeader {
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < SEGMENT_HEADER_SIZE {
            return Err(ProtocolError::frame_invalid(format!(
                "segment header is {} bytes, expected {SEGMENT_HEADER_SIZE}",
                bytes.len()
            )));
        }
        if bytes[0..8] != SEGMENT_MAGIC {
            return Err(ProtocolError::frame_invalid(
                "segment magic is not UKMCSEG1",
            ));
        }
        let mut session_id = [0u8; 16];
        session_id.copy_from_slice(&bytes[40..56]);
        let header = Self {
            version: u16_at(bytes, 8),
            header_size: u16_at(bytes, 10),
            endian_marker: u32_at(bytes, 12),
            layout_version: u32_at(bytes, 16),
            slot_count: u32_at(bytes, 20),
            slot_header_size: u32_at(bytes, 24),
            slot_stride: u32_at(bytes, 28),
            segment_size: u64_at(bytes, 32),
            session_id,
            reserved: u64_at(bytes, 56),
        };
        header.validate()?;
        Ok(header)
    }

    pub fn validate(&self) -> Result<()> {
        let fail = |detail: String| Err(ProtocolError::frame_invalid(detail));
        if self.version != 1 {
            return fail(format!("segment version is {}, expected 1", self.version));
        }
        if self.header_size as usize != SEGMENT_HEADER_SIZE {
            return fail(format!(
                "segment header_size is {}, expected {SEGMENT_HEADER_SIZE}",
                self.header_size
            ));
        }
        if self.endian_marker != ENDIAN_MARKER {
            return fail(format!(
                "segment endian marker is {:#010x}, expected {ENDIAN_MARKER:#010x}",
                self.endian_marker
            ));
        }
        if self.layout_version != LAYOUT_VERSION {
            return fail(format!(
                "segment layout version is {}, expected {LAYOUT_VERSION}",
                self.layout_version
            ));
        }
        if self.slot_count != SLOT_COUNT {
            return fail(format!(
                "segment slot count is {}, expected {SLOT_COUNT}",
                self.slot_count
            ));
        }
        if self.slot_header_size != SLOT_HEADER_SIZE {
            return fail(format!(
                "segment slot header size is {}, expected {SLOT_HEADER_SIZE}",
                self.slot_header_size
            ));
        }
        if !(MIN_SLOT_STRIDE..=MAX_SLOT_STRIDE).contains(&self.slot_stride)
            || !self.slot_stride.is_multiple_of(64)
        {
            return fail(format!(
                "segment slot stride {} is outside {MIN_SLOT_STRIDE}..={MAX_SLOT_STRIDE} or not a multiple of 64",
                self.slot_stride
            ));
        }
        let expected_size = SLOT_0_OFFSET as u64 + 3 * self.slot_stride as u64;
        if self.segment_size != expected_size {
            return fail(format!(
                "segment size is {}, expected {expected_size}",
                self.segment_size
            ));
        }
        if self.reserved != 0 {
            return fail("segment reserved field is nonzero".into());
        }
        Ok(())
    }

    pub fn encode(&self) -> Result<[u8; SEGMENT_HEADER_SIZE]> {
        self.validate()?;
        let mut bytes = [0u8; SEGMENT_HEADER_SIZE];
        bytes[0..8].copy_from_slice(&SEGMENT_MAGIC);
        put_u16(&mut bytes, 8, self.version);
        put_u16(&mut bytes, 10, self.header_size);
        put_u32(&mut bytes, 12, self.endian_marker);
        put_u32(&mut bytes, 16, self.layout_version);
        put_u32(&mut bytes, 20, self.slot_count);
        put_u32(&mut bytes, 24, self.slot_header_size);
        put_u32(&mut bytes, 28, self.slot_stride);
        put_u64(&mut bytes, 32, self.segment_size);
        bytes[40..56].copy_from_slice(&self.session_id);
        put_u64(&mut bytes, 56, self.reserved);
        Ok(bytes)
    }
}

/// Expected identity of a mapped frame segment.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SegmentExpectations<'a> {
    pub session: &'a str,
    pub slot_stride: u32,
    pub segment_size: u64,
}

/// Validate the first 128 bytes of a mapped segment before trusting the
/// mailbox: the header, the session identity, the mailbox word and the
/// reserved zero bytes at 68 to 127.
pub fn validate_segment_prefix(
    bytes: &[u8],
    expected: &SegmentExpectations<'_>,
) -> Result<(SegmentHeader, Mailbox)> {
    if bytes.len() < SLOT_0_OFFSET {
        return Err(ProtocolError::frame_invalid(format!(
            "segment prefix is {} bytes, expected at least {SLOT_0_OFFSET}",
            bytes.len()
        )));
    }
    let header = SegmentHeader::decode(&bytes[..SEGMENT_HEADER_SIZE])?;
    if header.slot_stride != expected.slot_stride {
        return Err(ProtocolError::frame_invalid(format!(
            "segment slot stride {} does not match welcome {}",
            header.slot_stride, expected.slot_stride
        )));
    }
    if header.segment_size != expected.segment_size {
        return Err(ProtocolError::frame_invalid(format!(
            "segment size {} does not match mapped size {}",
            header.segment_size, expected.segment_size
        )));
    }
    let session = crate::hex::decode_hex32(expected.session)
        .map_err(|error| ProtocolError::frame_invalid(format!("session id: {}", error.detail())))?;
    if header.session_id != session {
        return Err(ProtocolError::frame_invalid(
            "segment session id does not match the rendezvous session",
        ));
    }
    let mailbox = Mailbox::decode(u32_at(bytes, MAILBOX_OFFSET))?;
    if bytes[MAILBOX_OFFSET + MAILBOX_WORD_SIZE..SLOT_0_OFFSET]
        .iter()
        .any(|byte| *byte != 0)
    {
        return Err(ProtocolError::frame_invalid(
            "segment bytes 68 to 127 are nonzero",
        ));
    }
    Ok((header, mailbox))
}

/// The 32-bit mailbox word that hands a slot from producer to consumer.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Mailbox {
    pub front: u8,
    pub back: u8,
    pub new: bool,
}

impl Mailbox {
    pub const INITIAL: Self = Self {
        front: 0,
        back: 0,
        new: false,
    };

    pub fn decode(word: u32) -> Result<Self> {
        if word >> 5 != 0 {
            return Err(ProtocolError::frame_invalid(format!(
                "mailbox reserved bits are {:#x}, expected 0",
                word >> 5
            )));
        }
        let mailbox = Self {
            front: (word & 0b11) as u8,
            back: ((word >> 2) & 0b11) as u8,
            new: word & 0b1_0000 != 0,
        };
        mailbox.validate()?;
        Ok(mailbox)
    }

    pub fn encode(&self) -> Result<u32> {
        self.validate()?;
        Ok(u32::from(self.front) | (u32::from(self.back) << 2) | (u32::from(self.new) << 4))
    }

    pub fn validate(&self) -> Result<()> {
        if self.front > 2 {
            return Err(ProtocolError::frame_invalid(format!(
                "mailbox front is {}, expected 0..=2",
                self.front
            )));
        }
        if self.back > 2 {
            return Err(ProtocolError::frame_invalid(format!(
                "mailbox back is {}, expected 0..=2",
                self.back
            )));
        }
        Ok(())
    }

    /// The slot the producer may write next: neither front nor back.
    pub fn free_slot(&self) -> u8 {
        if self.front == self.back {
            (self.front + 1) % 3
        } else {
            3 - self.front - self.back
        }
    }

    /// The consumer's take: front moves to back and NEW clears.
    pub fn take(&self) -> Self {
        Self {
            front: self.back,
            back: self.back,
            new: false,
        }
    }

    /// The producer's publish of `slot`.
    pub fn publish(&self, slot: u8) -> Result<Self> {
        if slot > 2 {
            return Err(ProtocolError::frame_invalid(format!(
                "mailbox publish slot is {slot}, expected 0..=2"
            )));
        }
        if slot == self.front {
            return Err(ProtocolError::frame_invalid(
                "mailbox publish would overwrite the front slot",
            ));
        }
        Ok(Self {
            front: self.front,
            back: slot,
            new: true,
        })
    }
}

/// Pixel format of a plane.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlaneFormat {
    Rgba8 = 1,
    R8 = 2,
}

impl PlaneFormat {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            1 => Some(Self::Rgba8),
            2 => Some(Self::R8),
            _ => None,
        }
    }

    pub const fn bytes_per_pixel(self) -> u32 {
        match self {
            Self::Rgba8 => 4,
            Self::R8 => 1,
        }
    }
}

/// Row order of a plane.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlaneOrigin {
    TopLeft = 0,
    BottomLeft = 1,
}

impl PlaneOrigin {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            0 => Some(Self::TopLeft),
            1 => Some(Self::BottomLeft),
            _ => None,
        }
    }
}

/// Colour space of a plane.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ColorSpace {
    Srgb = 0,
    Linear = 1,
}

impl ColorSpace {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            0 => Some(Self::Srgb),
            1 => Some(Self::Linear),
            _ => None,
        }
    }
}

/// What a plane carries.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlanePurpose {
    SceneColor = 1,
    StainMask = 2,
    OilLayer = 3,
}

impl PlanePurpose {
    pub fn from_u8(value: u8) -> Option<Self> {
        match value {
            1 => Some(Self::SceneColor),
            2 => Some(Self::StainMask),
            3 => Some(Self::OilLayer),
            _ => None,
        }
    }
}

/// One 32-byte plane descriptor inside a frame header.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlaneDescriptor {
    pub offset: u32,
    pub byte_length: u32,
    pub width: u32,
    pub height: u32,
    pub stride: u32,
    pub format: PlaneFormat,
    pub origin: PlaneOrigin,
    pub color_space: ColorSpace,
    pub purpose: PlanePurpose,
    pub flags: u32,
    pub reserved: u32,
}

impl PlaneDescriptor {
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < PLANE_DESCRIPTOR_SIZE {
            return Err(ProtocolError::frame_invalid(
                "plane descriptor is shorter than 32 bytes",
            ));
        }
        let format = PlaneFormat::from_u8(bytes[20]).ok_or_else(|| {
            ProtocolError::frame_invalid(format!("plane format {} is unknown", bytes[20]))
        })?;
        let origin = PlaneOrigin::from_u8(bytes[21]).ok_or_else(|| {
            ProtocolError::frame_invalid(format!("plane origin {} is unknown", bytes[21]))
        })?;
        let color_space = ColorSpace::from_u8(bytes[22]).ok_or_else(|| {
            ProtocolError::frame_invalid(format!("plane color space {} is unknown", bytes[22]))
        })?;
        let purpose = PlanePurpose::from_u8(bytes[23]).ok_or_else(|| {
            ProtocolError::frame_invalid(format!("plane purpose {} is unknown", bytes[23]))
        })?;
        Ok(Self {
            offset: u32_at(bytes, 0),
            byte_length: u32_at(bytes, 4),
            width: u32_at(bytes, 8),
            height: u32_at(bytes, 12),
            stride: u32_at(bytes, 16),
            format,
            origin,
            color_space,
            purpose,
            flags: u32_at(bytes, 24),
            reserved: u32_at(bytes, 28),
        })
    }

    pub fn encode(&self) -> [u8; PLANE_DESCRIPTOR_SIZE] {
        let mut bytes = [0u8; PLANE_DESCRIPTOR_SIZE];
        put_u32(&mut bytes, 0, self.offset);
        put_u32(&mut bytes, 4, self.byte_length);
        put_u32(&mut bytes, 8, self.width);
        put_u32(&mut bytes, 12, self.height);
        put_u32(&mut bytes, 16, self.stride);
        bytes[20] = self.format as u8;
        bytes[21] = self.origin as u8;
        bytes[22] = self.color_space as u8;
        bytes[23] = self.purpose as u8;
        put_u32(&mut bytes, 24, self.flags);
        put_u32(&mut bytes, 28, self.reserved);
        bytes
    }

    fn validate(&self, limits: &FrameLimits) -> Result<()> {
        let fail = |detail: String| Err(ProtocolError::frame_invalid(detail));
        if self.width == 0
            || self.height == 0
            || self.width > MAX_PLANE_DIMENSION
            || self.height > MAX_PLANE_DIMENSION
        {
            return fail(format!(
                "plane {}x{} is outside 1..={MAX_PLANE_DIMENSION}",
                self.width, self.height
            ));
        }
        if self.width != u32::from(limits.width_max) || self.height != u32::from(limits.height_max)
        {
            return fail(format!(
                "plane {}x{} differs from negotiated {}x{}",
                self.width, self.height, limits.width_max, limits.height_max
            ));
        }
        if self.color_space != ColorSpace::Srgb {
            return fail("plane color space must be 0 (sRGB) in version 1".into());
        }
        match (self.format, self.purpose) {
            (PlaneFormat::Rgba8, PlanePurpose::SceneColor | PlanePurpose::OilLayer) => {}
            (PlaneFormat::R8, PlanePurpose::StainMask) => {}
            _ => {
                return fail(format!(
                    "plane format {:?} is not valid for purpose {:?}",
                    self.format, self.purpose
                ));
            }
        }
        let expected_stride = align4(self.width * self.format.bytes_per_pixel());
        if self.stride != expected_stride {
            return fail(format!(
                "plane stride is {}, expected {expected_stride}",
                self.stride
            ));
        }
        let expected_length = u64::from(self.stride) * u64::from(self.height);
        if u64::from(self.byte_length) != expected_length {
            return fail(format!(
                "plane byte length is {}, expected {expected_length}",
                self.byte_length
            ));
        }
        if self.byte_length > MAX_PLANE_BYTES {
            return fail(format!(
                "plane byte length {} exceeds {MAX_PLANE_BYTES}",
                self.byte_length
            ));
        }
        if self.offset < SLOT_HEADER_SIZE {
            return fail(format!("plane offset {} is below 128", self.offset));
        }
        if !self.offset.is_multiple_of(4) {
            return fail(format!(
                "plane offset {} is not a multiple of 4",
                self.offset
            ));
        }
        if u64::from(self.offset) + u64::from(self.byte_length) > u64::from(limits.slot_stride) {
            return fail("plane does not fit inside the slot".into());
        }
        if self.flags & !1 != 0 {
            return fail(format!("plane flags {:#x} use undefined bits", self.flags));
        }
        if self.flags & 1 != 0 && self.format != PlaneFormat::Rgba8 {
            return fail("plane premultiplied flag is only valid for RGBA8".into());
        }
        if self.reserved != 0 {
            return fail("plane reserved field is nonzero".into());
        }
        Ok(())
    }
}

/// The 128-byte frame header at the start of every slot.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FrameHeader {
    pub plane_count: u8,
    pub frame_id: u64,
    pub planes: Vec<PlaneDescriptor>,
}

impl FrameHeader {
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < FRAME_HEADER_SIZE {
            return Err(ProtocolError::frame_invalid(format!(
                "frame header is {} bytes, expected {FRAME_HEADER_SIZE}",
                bytes.len()
            )));
        }
        if bytes[0..8] != FRAME_MAGIC {
            return Err(ProtocolError::frame_invalid("frame magic is not UKMCFR01"));
        }
        if u16_at(bytes, 8) != 1 {
            return Err(ProtocolError::frame_invalid("frame version is not 1"));
        }
        if u16_at(bytes, 10) as usize != FRAME_HEADER_SIZE {
            return Err(ProtocolError::frame_invalid("frame header_size is not 128"));
        }
        let plane_count = bytes[12];
        if !(1..=MAX_PLANES).contains(&plane_count) {
            return Err(ProtocolError::frame_invalid(format!(
                "frame plane count is {plane_count}, expected 1..={MAX_PLANES}"
            )));
        }
        if bytes[13] != 0 {
            return Err(ProtocolError::frame_invalid("frame flags are nonzero"));
        }
        if u16_at(bytes, 14) != 0 {
            return Err(ProtocolError::frame_invalid(
                "frame reserved field is nonzero",
            ));
        }
        if u64_at(bytes, 24) != 0 {
            return Err(ProtocolError::frame_invalid(
                "frame reserved2 field is nonzero",
            ));
        }
        let mut planes = Vec::with_capacity(usize::from(plane_count));
        for index in 0..usize::from(plane_count) {
            let start = 32 + index * PLANE_DESCRIPTOR_SIZE;
            planes.push(PlaneDescriptor::decode(
                &bytes[start..start + PLANE_DESCRIPTOR_SIZE],
            )?);
        }
        for index in usize::from(plane_count)..3 {
            let start = 32 + index * PLANE_DESCRIPTOR_SIZE;
            if bytes[start..start + PLANE_DESCRIPTOR_SIZE]
                .iter()
                .any(|byte| *byte != 0)
            {
                return Err(ProtocolError::frame_invalid(format!(
                    "plane descriptor {index} is nonzero above plane_count"
                )));
            }
        }
        Ok(Self {
            plane_count,
            frame_id: u64_at(bytes, 16),
            planes,
        })
    }

    pub fn encode(&self) -> Result<[u8; FRAME_HEADER_SIZE]> {
        if usize::from(self.plane_count) != self.planes.len() || self.plane_count > MAX_PLANES {
            return Err(ProtocolError::frame_invalid(format!(
                "frame plane count {} does not match {} descriptors",
                self.plane_count,
                self.planes.len()
            )));
        }
        let mut bytes = [0u8; FRAME_HEADER_SIZE];
        bytes[0..8].copy_from_slice(&FRAME_MAGIC);
        put_u16(&mut bytes, 8, 1);
        put_u16(&mut bytes, 10, FRAME_HEADER_SIZE as u16);
        bytes[12] = self.plane_count;
        put_u64(&mut bytes, 16, self.frame_id);
        for (index, plane) in self.planes.iter().enumerate() {
            let start = 32 + index * PLANE_DESCRIPTOR_SIZE;
            bytes[start..start + PLANE_DESCRIPTOR_SIZE].copy_from_slice(&plane.encode());
        }
        Ok(bytes)
    }
}

/// Limits negotiated in `welcome` that a slot must respect.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FrameLimits {
    pub width_max: u16,
    pub height_max: u16,
    pub max_planes: u8,
    pub slot_stride: u32,
}

/// One validated plane with its byte range inside the slot.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ValidatedPlane {
    pub descriptor: PlaneDescriptor,
    pub range: std::ops::Range<usize>,
}

/// A slot that passed every check.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ValidatedFrame {
    pub frame_id: u64,
    pub planes: Vec<ValidatedPlane>,
}

impl ValidatedFrame {
    /// The required purpose 1 scene colour plane.
    pub fn color(&self) -> &ValidatedPlane {
        self.planes
            .iter()
            .find(|plane| plane.descriptor.purpose == PlanePurpose::SceneColor)
            .expect("a validated frame always has a colour plane")
    }

    pub fn is_newer_than(&self, last_frame_id: u64) -> bool {
        self.frame_id > last_frame_id
    }
}

/// Validate a complete slot image against the negotiated limits.
pub fn validate_slot(slot: &[u8], limits: &FrameLimits) -> Result<ValidatedFrame> {
    if !(MIN_SLOT_STRIDE..=MAX_SLOT_STRIDE).contains(&limits.slot_stride)
        || !limits.slot_stride.is_multiple_of(64)
    {
        return Err(ProtocolError::frame_invalid(format!(
            "slot stride {} is outside {MIN_SLOT_STRIDE}..={MAX_SLOT_STRIDE} or not a multiple of 64",
            limits.slot_stride
        )));
    }
    if slot.len() < limits.slot_stride as usize {
        return Err(ProtocolError::frame_invalid(format!(
            "slot is {} bytes, negotiated stride is {}",
            slot.len(),
            limits.slot_stride
        )));
    }
    let header = FrameHeader::decode(&slot[..FRAME_HEADER_SIZE])?;
    if !(1..=MAX_PLANES).contains(&header.plane_count) {
        return Err(ProtocolError::frame_invalid(format!(
            "frame plane count is {}, expected 1..={MAX_PLANES}",
            header.plane_count
        )));
    }
    if header.plane_count > limits.max_planes {
        return Err(ProtocolError::frame_invalid(format!(
            "frame plane count {} exceeds negotiated {}",
            header.plane_count, limits.max_planes
        )));
    }
    if header.frame_id == 0 {
        return Err(ProtocolError::frame_invalid("frame id is 0"));
    }

    let mut planes = Vec::new();
    let mut purposes = Vec::new();
    let mut total = 0u64;
    for plane in &header.planes {
        plane.validate(limits)?;
        if purposes.contains(&plane.purpose) {
            return Err(ProtocolError::frame_invalid(format!(
                "duplicate plane purpose {:?}",
                plane.purpose
            )));
        }
        purposes.push(plane.purpose);
        total += u64::from(plane.byte_length);
        planes.push(ValidatedPlane {
            range: plane.offset as usize..(plane.offset + plane.byte_length) as usize,
            descriptor: plane.clone(),
        });
    }
    if !purposes.contains(&PlanePurpose::SceneColor) {
        return Err(ProtocolError::frame_invalid(
            "frame has no scene colour plane",
        ));
    }
    if total > u64::from(MAX_PLANE_BYTES) {
        return Err(ProtocolError::frame_invalid(format!(
            "frame plane bytes {total} exceed {MAX_PLANE_BYTES}"
        )));
    }
    planes.sort_by_key(|plane| plane.range.start);
    for pair in planes.windows(2) {
        if pair[0].range.end > pair[1].range.start {
            return Err(ProtocolError::frame_invalid("planes overlap"));
        }
    }
    Ok(ValidatedFrame {
        frame_id: header.frame_id,
        planes,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;

    fn limits() -> FrameLimits {
        FrameLimits {
            width_max: 2,
            height_max: 2,
            max_planes: 3,
            slot_stride: 1024,
        }
    }

    fn color_plane() -> PlaneDescriptor {
        PlaneDescriptor {
            offset: 128,
            byte_length: 16,
            width: 2,
            height: 2,
            stride: 8,
            format: PlaneFormat::Rgba8,
            origin: PlaneOrigin::TopLeft,
            color_space: ColorSpace::Srgb,
            purpose: PlanePurpose::SceneColor,
            flags: 0,
            reserved: 0,
        }
    }

    fn header(planes: &[PlaneDescriptor]) -> FrameHeader {
        FrameHeader {
            plane_count: planes.len() as u8,
            frame_id: 7,
            planes: planes.to_vec(),
        }
    }

    fn slot_with(header: &FrameHeader) -> Vec<u8> {
        let mut slot = vec![0u8; 1024];
        slot[..FRAME_HEADER_SIZE].copy_from_slice(&header.encode().unwrap());
        slot
    }

    #[test]
    fn segment_round_trips() {
        let header = SegmentHeader {
            version: 1,
            header_size: 64,
            endian_marker: ENDIAN_MARKER,
            layout_version: 1,
            slot_count: 3,
            slot_header_size: 128,
            slot_stride: 1024,
            segment_size: 128 + 3 * 1024,
            session_id: [7u8; 16],
            reserved: 0,
        };
        let bytes = header.encode().unwrap();
        assert_eq!(SegmentHeader::decode(&bytes).unwrap(), header);
    }

    #[test]
    fn segment_rejects_wrong_magic_and_sizes() {
        let header = SegmentHeader {
            version: 1,
            header_size: 64,
            endian_marker: ENDIAN_MARKER,
            layout_version: 1,
            slot_count: 3,
            slot_header_size: 128,
            slot_stride: 1024,
            segment_size: 128 + 3 * 1024,
            session_id: [7u8; 16],
            reserved: 0,
        };
        let mut bytes = header.encode().unwrap();
        bytes[0] = b'X';
        assert_eq!(
            SegmentHeader::decode(&bytes).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
        let mut bytes = header.encode().unwrap();
        bytes[28..32].copy_from_slice(&1000u32.to_le_bytes());
        assert_eq!(
            SegmentHeader::decode(&bytes).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
    }

    #[test]
    fn mailbox_never_reuses_front_or_back() {
        let mut mailbox = Mailbox::INITIAL;
        assert_eq!(mailbox.free_slot(), 1);
        mailbox = mailbox.publish(1).unwrap();
        assert_eq!((mailbox.front, mailbox.back, mailbox.new), (0, 1, true));
        assert_eq!(mailbox.free_slot(), 2);
        mailbox = mailbox.take();
        assert_eq!((mailbox.front, mailbox.back, mailbox.new), (1, 1, false));
        mailbox = mailbox.publish(2).unwrap();
        assert_eq!(mailbox.free_slot(), 0);
        mailbox = mailbox.take();
        assert_eq!(mailbox.free_slot(), 0);
        let word = mailbox.encode().unwrap();
        assert_eq!(Mailbox::decode(word).unwrap(), mailbox);
    }

    #[test]
    fn mailbox_rejects_reserved_bits_and_slot_three() {
        assert_eq!(
            Mailbox::decode(1 << 5).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
        assert_eq!(
            Mailbox::decode(0b11).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
        assert_eq!(
            Mailbox::INITIAL.publish(0).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
    }

    #[test]
    fn a_valid_slot_passes() {
        let header = header(&[color_plane()]);
        let frame = validate_slot(&slot_with(&header), &limits()).unwrap();
        assert_eq!(frame.frame_id, 7);
        assert_eq!(frame.color().descriptor.width, 2);
    }

    #[test]
    fn rejects_bad_stride_and_overlap() {
        let mut plane = color_plane();
        plane.stride = 4;
        let error = validate_slot(&slot_with(&header(&[plane])), &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);

        let mut second = color_plane();
        second.purpose = PlanePurpose::OilLayer;
        second.offset = 136;
        let error =
            validate_slot(&slot_with(&header(&[color_plane(), second])), &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);
    }

    #[test]
    fn rejects_missing_colour_plane() {
        let mut plane = color_plane();
        plane.purpose = PlanePurpose::StainMask;
        plane.format = PlaneFormat::R8;
        plane.stride = 4;
        plane.byte_length = 8;
        let error = validate_slot(&slot_with(&header(&[plane])), &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);
    }

    #[test]
    fn rejects_nonzero_unused_descriptor() {
        let mut slot = slot_with(&header(&[color_plane()]));
        // Second descriptor starts at 64 and is unused with plane_count 1.
        slot[64] = 1;
        let error = validate_slot(&slot, &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);
    }

    #[test]
    fn rejects_linear_color_space() {
        let mut plane = color_plane();
        plane.color_space = ColorSpace::Linear;
        let error = validate_slot(&slot_with(&header(&[plane])), &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);
    }

    #[test]
    fn rejects_plane_size_that_differs_from_negotiated() {
        let mut plane = color_plane();
        plane.width = 1;
        plane.stride = 4;
        plane.byte_length = 4;
        let error = validate_slot(&slot_with(&header(&[plane])), &limits()).unwrap_err();
        assert_eq!(error.code(), ErrorCode::FrameInvalid);
    }

    #[test]
    fn segment_prefix_checks_identity_and_zero_bytes() {
        let stride = 1024u32;
        let session = "0123456789abcdef0123456789abcdef";
        let header = SegmentHeader {
            version: 1,
            header_size: 64,
            endian_marker: ENDIAN_MARKER,
            layout_version: 1,
            slot_count: 3,
            slot_header_size: 128,
            slot_stride: stride,
            segment_size: 128 + 3 * u64::from(stride),
            session_id: crate::hex::decode_hex32(session).unwrap(),
            reserved: 0,
        };
        let expected = SegmentExpectations {
            session,
            slot_stride: stride,
            segment_size: 128 + 3 * u64::from(stride),
        };
        let mut prefix = vec![0u8; SLOT_0_OFFSET];
        prefix[..SEGMENT_HEADER_SIZE].copy_from_slice(&header.encode().unwrap());
        let (decoded, mailbox) = validate_segment_prefix(&prefix, &expected).unwrap();
        assert_eq!(decoded, header);
        assert_eq!(mailbox, Mailbox::INITIAL);

        let mut bad = prefix.clone();
        bad[100] = 1;
        assert_eq!(
            validate_segment_prefix(&bad, &expected).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );

        let mut bad = prefix.clone();
        bad[MAILBOX_OFFSET] = 1 << 5;
        assert_eq!(
            validate_segment_prefix(&bad, &expected).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );

        let other = SegmentExpectations {
            session: "ffffffffffffffffffffffffffffffff",
            ..expected
        };
        assert_eq!(
            validate_segment_prefix(&prefix, &other).unwrap_err().code(),
            ErrorCode::FrameInvalid
        );
    }
}
