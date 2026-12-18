// SPDX-License-Identifier: MIT
//! The frame side of the link: create the shared segment the ULTRAKILL plugin
//! writes into, take complete frames from its three-slot mailbox, and read the
//! TCP fallback records. The layouts and validation come from `ukmc_protocol`.

use std::fs::{File, OpenOptions};
use std::io;
use std::os::fd::AsRawFd;
use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
use std::path::Path;
use std::ptr;
use std::sync::atomic::{AtomicU32, Ordering};

use ukmc_protocol::frame::{
    ENDIAN_MARKER, FrameLimits, LAYOUT_VERSION, MAILBOX_OFFSET, Mailbox, PlaneOrigin,
    SEGMENT_HEADER_SIZE, SLOT_0_OFFSET, SLOT_COUNT, SLOT_HEADER_SIZE, SegmentExpectations,
    SegmentHeader, validate_segment_prefix, validate_slot,
};
use ukmc_protocol::hex;
use ukmc_protocol::{ProtocolError, Result};

/// `O_NOFOLLOW` on Linux. The file is created by us, but a replacement path
/// must never be followed.
const O_NOFOLLOW: i32 = 0o400000;
const PROT_READ: i32 = 1;
const PROT_WRITE: i32 = 2;
const MAP_SHARED: i32 = 1;
const MADV_DONTDUMP: i32 = 16;

unsafe extern "C" {
    fn mmap(
        address: *mut std::ffi::c_void,
        length: usize,
        protection: i32,
        flags: i32,
        fd: i32,
        offset: i64,
    ) -> *mut std::ffi::c_void;
    fn munmap(address: *mut std::ffi::c_void, length: usize) -> i32;
    fn madvise(address: *mut std::ffi::c_void, length: usize, advice: i32) -> i32;
    fn mlock(address: *const std::ffi::c_void, length: usize) -> i32;
}

/// One complete colour frame, already in top-left row order.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Frame {
    pub id: u64,
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
}

/// The mod's mapping of the frame segment.
pub struct SegmentMap {
    address: *mut u8,
    length: usize,
    slot_stride: u32,
    limits: FrameLimits,
    last_frame_id: u64,
    _file: File,
}

// The mapping is shared between the worker that reads it and the tick hook
// that only sees the copied `Frame`; access to `take` stays on one thread.
unsafe impl Send for SegmentMap {}

impl SegmentMap {
    /// Create `frame-<session>.bin` with mode 0600, size it for `slot_stride`,
    /// map it and write the segment header with a zero mailbox.
    pub fn create(
        path: &Path,
        session: &str,
        slot_stride: u32,
        limits: FrameLimits,
    ) -> io::Result<Self> {
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create_new(true)
            .mode(0o600)
            .custom_flags(O_NOFOLLOW)
            .open(path)?;
        let meta = file.metadata()?;
        if !meta.is_file() || meta.mode() & 0o777 != 0o600 {
            return Err(io::Error::new(
                io::ErrorKind::PermissionDenied,
                "frame file is not a 0600 regular file",
            ));
        }
        let segment_size = SLOT_0_OFFSET as u64 + 3 * u64::from(slot_stride);
        file.set_len(segment_size)?;
        let length = segment_size as usize;
        // SAFETY: a fresh mapping of our own file, checked below.
        let address = unsafe {
            mmap(
                ptr::null_mut(),
                length,
                PROT_READ | PROT_WRITE,
                MAP_SHARED,
                file.as_raw_fd(),
                0,
            )
        };
        if address.is_null() || address as isize == -1 {
            return Err(io::Error::last_os_error());
        }
        let header = SegmentHeader {
            version: 1,
            header_size: SEGMENT_HEADER_SIZE as u16,
            endian_marker: ENDIAN_MARKER,
            layout_version: LAYOUT_VERSION,
            slot_count: SLOT_COUNT,
            slot_header_size: SLOT_HEADER_SIZE,
            slot_stride,
            segment_size,
            session_id: hex::decode_hex32(session).map_err(|error| {
                io::Error::new(io::ErrorKind::InvalidInput, error.detail().to_owned())
            })?,
            reserved: 0,
        };
        let encoded = header.encode().map_err(protocol_io)?;
        // SAFETY: the mapping is `length` bytes and we hold it alone here.
        unsafe {
            let bytes = std::slice::from_raw_parts_mut(address.cast::<u8>(), length);
            bytes.fill(0);
            bytes[..SEGMENT_HEADER_SIZE].copy_from_slice(&encoded);
            let _ = madvise(address, length, MADV_DONTDUMP);
            let _ = mlock(address.cast(), length);
        }
        Ok(Self {
            address: address.cast(),
            length,
            slot_stride,
            limits,
            last_frame_id: 0,
            _file: file,
        })
    }

    /// Reset per-connection frame tracking when a new plugin session connects
    /// to the same shared segment, since the new producer restarts frame ids at 1.
    pub fn reset_session(&mut self) {
        self.last_frame_id = 0;
    }

    /// Take the newest published frame, if any. A stale frame is discarded.
    pub fn take(&mut self) -> Result<Option<Frame>> {
        // SAFETY: the mailbox word is a 4-byte aligned atomic inside the
        // mapped segment, and the producer follows the same layout.
        let mailbox = unsafe { &*self.address.add(MAILBOX_OFFSET).cast::<AtomicU32>() };
        let mut word = mailbox.load(Ordering::Acquire);
        let mut state = Mailbox::decode(word)?;
        if !state.new {
            return Ok(None);
        }
        let mut taken = state.take().encode()?;
        loop {
            match mailbox.compare_exchange(word, taken, Ordering::AcqRel, Ordering::Acquire) {
                Ok(_) => break,
                Err(actual) => {
                    word = actual;
                    state = Mailbox::decode(word)?;
                    if !state.new {
                        return Ok(None);
                    }
                    taken = state.take().encode()?;
                }
            }
        }
        let base = SLOT_0_OFFSET + usize::from(state.back) * self.slot_stride as usize;
        if base + self.slot_stride as usize > self.length {
            return Err(ProtocolError::frame_invalid(
                "slot leaves the mapped segment",
            ));
        }
        // SAFETY: the slot lies inside the mapping and the mailbox take above
        // means the producer will not write this slot until it is published.
        let slot = unsafe {
            std::slice::from_raw_parts(self.address.add(base), self.slot_stride as usize)
        };
        let frame = validate_slot(slot, &self.limits)?;
        if !frame.is_newer_than(self.last_frame_id) {
            return Ok(None);
        }
        let colour = frame.color();
        let descriptor = colour.descriptor.clone();
        let pixels = &slot[colour.range.clone()];
        self.last_frame_id = frame.frame_id;
        let stride = descriptor.stride as usize;
        let height = descriptor.height as usize;
        let width = descriptor.width as usize;
        let rgba = match descriptor.origin {
            PlaneOrigin::TopLeft => pixels.to_vec(),
            PlaneOrigin::BottomLeft => {
                let mut flipped = Vec::with_capacity(height * width * 4);
                for row in (0..height).rev() {
                    flipped.extend_from_slice(&pixels[row * stride..row * stride + width * 4]);
                }
                flipped
            }
        };
        Ok(Some(Frame {
            id: frame.frame_id,
            width: descriptor.width,
            height: descriptor.height,
            rgba,
        }))
    }

    /// Validate the mapped prefix against the session and mailbox.
    pub fn validate(&self, session: &str) -> Result<()> {
        // SAFETY: the first 128 bytes are inside the mapping.
        let prefix = unsafe { std::slice::from_raw_parts(self.address, SLOT_0_OFFSET) };
        validate_segment_prefix(
            prefix,
            &SegmentExpectations {
                session,
                slot_stride: self.slot_stride,
                segment_size: self.length as u64,
            },
        )
        .map(|_| ())
    }
}

impl Drop for SegmentMap {
    fn drop(&mut self) {
        // SAFETY: the address and length are the ones mmap returned.
        unsafe {
            munmap(self.address.cast(), self.length);
        }
    }
}

fn protocol_io(error: ProtocolError) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, error.detail().to_owned())
}

/// Validate a TCP fallback record payload with the same slot rules.
pub fn tcp_frame(
    payload: &[u8],
    limits: &FrameLimits,
    last_frame_id: u64,
) -> Result<Option<Frame>> {
    let frame = validate_slot(payload, limits)?;
    if !frame.is_newer_than(last_frame_id) {
        return Ok(None);
    }
    let colour = frame.color();
    let descriptor = colour.descriptor.clone();
    let pixels = payload[colour.range.clone()].to_vec();
    let stride = descriptor.stride as usize;
    let height = descriptor.height as usize;
    let width = descriptor.width as usize;
    let rgba = match descriptor.origin {
        PlaneOrigin::TopLeft => pixels,
        PlaneOrigin::BottomLeft => {
            let mut flipped = Vec::with_capacity(pixels.len());
            for row in (0..height).rev() {
                flipped.extend_from_slice(&pixels[row * stride..row * stride + width * 4]);
            }
            flipped
        }
    };
    Ok(Some(Frame {
        id: frame.frame_id,
        width: descriptor.width,
        height: descriptor.height,
        rgba,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use ukmc_protocol::frame::{
        ColorSpace, FrameHeader, PlaneDescriptor, PlaneFormat, PlanePurpose,
    };

    fn limits() -> FrameLimits {
        FrameLimits {
            width_max: 2,
            height_max: 2,
            max_planes: 1,
            slot_stride: 192,
        }
    }

    #[test]
    fn takes_a_published_frame_and_flips_bottom_left() {
        let dir = std::env::temp_dir().join(format!(
            "ukmc-frame-test-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("frame-0123456789abcdef0123456789abcdef.bin");
        let session = "0123456789abcdef0123456789abcdef";
        let limits = limits();
        let mut map = SegmentMap::create(&path, session, limits.slot_stride, limits).unwrap();
        map.validate(session).unwrap();
        assert_eq!(map.take().unwrap(), None);

        // Write a 2x2 bottom-left frame into slot 1 and publish it.
        let slot = 1usize;
        let base = SLOT_0_OFFSET + slot * limits.slot_stride as usize;
        let header = FrameHeader {
            plane_count: 1,
            frame_id: 1,
            planes: vec![PlaneDescriptor {
                offset: 128,
                byte_length: 2 * 2 * 4,
                width: 2,
                height: 2,
                stride: 8,
                format: PlaneFormat::Rgba8,
                origin: PlaneOrigin::BottomLeft,
                color_space: ColorSpace::Srgb,
                purpose: PlanePurpose::SceneColor,
                flags: 0,
                reserved: 0,
            }],
        };
        // SAFETY: test-only writes inside the mapped segment.
        unsafe {
            let segment = std::slice::from_raw_parts_mut(map.address, map.length);
            segment[base..base + 128].copy_from_slice(&header.encode().unwrap());
            let pixels = [1u8, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
            segment[base + 128..base + 144].copy_from_slice(&pixels);
            let mailbox = &*map.address.add(MAILBOX_OFFSET).cast::<AtomicU32>();
            mailbox.store(
                Mailbox {
                    front: 0,
                    back: slot as u8,
                    new: true,
                }
                .encode()
                .unwrap(),
                Ordering::Release,
            );
        }
        let frame = map.take().unwrap().unwrap();
        assert_eq!(frame.id, 1);
        assert_eq!(frame.width, 2);
        assert_eq!(frame.height, 2);
        // Rows swap: the bottom row (9..16) becomes the first row.
        assert_eq!(&frame.rgba[..8], &[9, 10, 11, 12, 13, 14, 15, 16]);
        assert_eq!(&frame.rgba[8..], &[1, 2, 3, 4, 5, 6, 7, 8]);
        // Taken once, gone next time.
        assert_eq!(map.take().unwrap(), None);
        drop(map);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
