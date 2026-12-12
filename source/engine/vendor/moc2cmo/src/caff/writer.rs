use std::{borrow::Cow, io::{Cursor, Write}};

use byteorder::{BigEndian, WriteBytesExt};
use zip::{CompressionMethod, ZipWriter, write::SimpleFileOptions};

use crate::Result;

use super::{ArchiveEntry, Compression, int64_mask, invalid};

const MAGIC: &[u8; 4] = b"CAFF";
const FORMAT_ID: &[u8; 4] = b"----";
const NO_PREVIEW: u8 = 127;

pub(crate) fn encode_archive(entries: Vec<ArchiveEntry>, key: i32) -> Result<Vec<u8>> {
    let mut output = Vec::new();
    write_archive(entries.iter().map(|entry| (
        entry.path.as_str(), entry.tag.as_str(), entry.bytes.as_slice(), entry.compression
    )), key, &mut output)?;
    Ok(output)
}

pub(crate) fn write_archive<'a>(
    entries: impl IntoIterator<Item = (&'a str, &'a str, &'a [u8], Compression)>,
    key: i32,
    mut output: impl Write,
) -> Result<()> {
    let mut entries = entries.into_iter().map(|(path, tag, bytes, compression)| {
        let bytes = match compression {
            Compression::Raw => Cow::Borrowed(bytes),
            Compression::Fast => Cow::Owned(zip_contents(bytes)?),
        };
        Ok(StoredEntry { path, tag, bytes, compression, position_patch: 0 })
    }).collect::<Result<Vec<_>>>()?;

    let mut writer = CaffWriter::new();
    writer.bytes(MAGIC, 0);
    writer.bytes(&[0, 0, 0], 0);
    writer.bytes(FORMAT_ID, 0);
    writer.bytes(&[0, 0, 0], 0);
    writer.i32(key, 0);
    writer.zeros(8);

    writer.byte(NO_PREVIEW, 0);
    writer.byte(NO_PREVIEW, 0);
    writer.zeros(2);
    writer.i16(0, 0);
    writer.i16(0, 0);
    writer.i64(0, 0);
    writer.i32(0, 0);
    writer.zeros(8);

    let entry_count = i32::try_from(entries.len()).map_err(|_| invalid("too many entries"))?;
    writer.i32(entry_count, key);
    for entry in &mut entries {
        writer.string(entry.path, key)?;
        writer.string(entry.tag, key)?;
        entry.position_patch = writer.position();
        writer.i64(0, key);
        let size = i32::try_from(entry.bytes.len()).map_err(|_| invalid("entry is too large"))?;
        writer.i32(size, key);
        writer.byte(1, key);
        writer.byte(entry.compression as u8, key);
        writer.zeros(8);
    }

    let mut start = writer.position();
    for entry in &entries {
        writer.patch_i64(entry.position_patch, start as i64, key);
        start += entry.bytes.len();
    }
    let io_error = |error| invalid(format!("archive write failed: {error}"));
    output.write_all(&writer.finish()).map_err(io_error)?;
    let mut buffer = [0; 65536];
    for entry in &entries {
        for chunk in entry.bytes.chunks(buffer.len()) {
            for (destination, source) in buffer.iter_mut().zip(chunk) {
                *destination = *source ^ key as u8;
            }
            output.write_all(&buffer[..chunk.len()]).map_err(io_error)?;
        }
    }
    output.write_all(&[98, 99]).map_err(io_error)
}

struct StoredEntry<'a> {
    path: &'a str,
    tag: &'a str,
    bytes: Cow<'a, [u8]>,
    compression: Compression,
    position_patch: usize,
}

fn zip_contents(content: &[u8]) -> Result<Vec<u8>> {
    let mut archive = ZipWriter::new(Cursor::new(Vec::new()));
    let options = SimpleFileOptions::default()
        .compression_method(CompressionMethod::Deflated)
        .compression_level(Some(1));
    archive.start_file("contents", options).map_err(zip_error)?;
    archive.write_all(content).map_err(zip_error)?;
    archive.finish().map_err(zip_error).map(Cursor::into_inner)
}

fn zip_error(error: impl std::fmt::Display) -> crate::Error {
    invalid(format!("ZIP encoding failed: {error}"))
}

struct CaffWriter {
    bytes: Vec<u8>,
}

impl CaffWriter {
    fn new() -> Self {
        Self { bytes: Vec::new() }
    }

    fn position(&self) -> usize {
        self.bytes.len()
    }

    fn byte(&mut self, value: u8, key: i32) {
        self.bytes.push(value ^ key as u8);
    }

    fn i16(&mut self, value: i16, key: i32) {
        let encoded = value as u16 ^ key as u16;
        self.bytes.write_u16::<BigEndian>(encoded).unwrap();
    }

    fn i32(&mut self, value: i32, key: i32) {
        let encoded = value as u32 ^ key as u32;
        self.bytes.write_u32::<BigEndian>(encoded).unwrap();
    }

    fn i64(&mut self, value: i64, key: i32) {
        let encoded = value as u64 ^ int64_mask(key);
        self.bytes.write_u64::<BigEndian>(encoded).unwrap();
    }

    fn bytes(&mut self, bytes: &[u8], key: i32) {
        if key == 0 {
            self.bytes.extend_from_slice(bytes);
        } else {
            self.bytes
                .extend(bytes.iter().map(|byte| *byte ^ key as u8));
        }
    }

    fn string(&mut self, value: &str, key: i32) -> Result<()> {
        self.number(value.len(), key)?;
        self.bytes(value.as_bytes(), key);
        Ok(())
    }

    fn number(&mut self, value: usize, key: i32) -> Result<()> {
        if value >= 1 << 28 {
            return Err(invalid("archive string is too long"));
        }
        if value < 128 {
            self.byte(value as u8, key);
        } else if value < 16_384 {
            self.byte(((value >> 7) as u8 & 127) | 128, key);
            self.byte((value as u8) & 127, key);
        } else if value < 2_097_152 {
            self.byte(((value >> 14) as u8 & 127) | 128, key);
            self.byte(((value >> 7) as u8 & 127) | 128, key);
            self.byte((value as u8) & 127, key);
        } else {
            self.byte(((value >> 21) as u8 & 127) | 128, key);
            self.byte(((value >> 14) as u8 & 127) | 128, key);
            self.byte(((value >> 7) as u8 & 127) | 128, key);
            self.byte((value as u8) & 127, key);
        }
        Ok(())
    }

    fn zeros(&mut self, count: usize) {
        self.bytes.resize(self.bytes.len() + count, 0);
    }

    fn patch_i64(&mut self, offset: usize, value: i64, key: i32) {
        let encoded = (value as u64 ^ int64_mask(key)).to_be_bytes();
        self.bytes[offset..offset + 8].copy_from_slice(&encoded);
    }

    fn finish(self) -> Vec<u8> {
        self.bytes
    }
}
