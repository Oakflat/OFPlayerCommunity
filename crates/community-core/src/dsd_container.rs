//! Bounded, strict DSF/DSDIFF inspection and checked audio reads.
//! A malformed container must never be interpreted as headerless DSD.

use std::{
    fs::File,
    io::{Read, Seek, SeekFrom},
    path::Path,
};

const DSF_BLOCK_BYTES: u64 = 4096;
const MAX_HEADER_CHUNKS: usize = 4096;
const MAX_CHANNELS: u16 = 6;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum BitOrder {
    LeastFirst,
    MostFirst,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Layout {
    Dsf,
    Dff,
}

#[derive(Clone, Debug)]
pub(crate) struct DsdInfo {
    pub channels: u16,
    pub sample_rate: u32,
    pub sample_count: u64,
    pub bit_order: BitOrder,
    pub metadata: Option<(u64, u64)>,
    layout: Layout,
    audio_offset: u64,
}

impl DsdInfo {
    pub fn duration_seconds(&self) -> f64 {
        self.sample_count as f64 / self.sample_rate as f64
    }

    fn bytes_per_channel(&self) -> u64 {
        self.sample_count.div_ceil(8)
    }
}

pub(crate) fn inspect(path: &Path) -> Result<DsdInfo, String> {
    let mut file = File::open(path).map_err(|error| format!("Cannot open DSD file: {error}"))?;
    let length = file
        .metadata()
        .map_err(|error| format!("Cannot stat DSD file: {error}"))?
        .len();
    inspect_reader(path, &mut file, length)
}

pub(crate) fn inspect_reader(
    path: &Path,
    file: &mut (impl Read + Seek),
    length: u64,
) -> Result<DsdInfo, String> {
    let mut magic = [0; 4];
    file.read_exact(&mut magic)
        .map_err(|error| format!("Cannot read DSD header: {error}"))?;
    file.seek(SeekFrom::Start(0))
        .map_err(|error| error.to_string())?;
    match (
        path.extension()
            .and_then(|v| v.to_str())
            .map(str::to_ascii_lowercase)
            .as_deref(),
        magic,
    ) {
        (Some("dsf"), [b'D', b'S', b'D', b' ']) => inspect_dsf(file, length),
        (Some("dff"), [b'F', b'R', b'M', b'8']) => inspect_dff(file, length),
        (Some("dsf" | "dff"), _) => Err("Invalid DSD container signature.".into()),
        _ => Err("Only DSF and DFF containers are supported.".into()),
    }
}

fn inspect_dsf(file: &mut (impl Read + Seek), length: u64) -> Result<DsdInfo, String> {
    let mut header = [0u8; 92];
    file.read_exact(&mut header)
        .map_err(|error| format!("Truncated DSF header: {error}"))?;
    if &header[0..4] != b"DSD "
        || le64(&header[4..12]) != 28
        || le64(&header[12..20]) != length
        || &header[28..32] != b"fmt "
        || le64(&header[32..40]) != 52
        || le32(&header[40..44]) != 1
        || le32(&header[44..48]) != 0
        || le32(&header[76..80]) != 0
    {
        return Err("Invalid DSF header, version or declared file size.".into());
    }
    let channels = le32(&header[52..56]);
    let channel_type = le32(&header[48..52]);
    // Type 5 is FL/FR/C/LFE, which a channel-count-only output cannot describe safely.
    let expected_channels = match channel_type {
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 4,
        6 => 5,
        7 => 6,
        _ => 0,
    };
    if !(1..=u32::from(MAX_CHANNELS)).contains(&channels) || channels != expected_channels {
        return Err("Unsupported DSF channel layout.".into());
    }
    let sample_rate = le32(&header[56..60]);
    validate_rate(sample_rate)?;
    let bit_order = match le32(&header[60..64]) {
        1 => BitOrder::LeastFirst,
        8 => BitOrder::MostFirst,
        _ => return Err("Invalid DSF bit order.".into()),
    };
    let sample_count = le64(&header[64..72]);
    if sample_count == 0 || le32(&header[72..76]) != DSF_BLOCK_BYTES as u32 {
        return Err("Invalid DSF sample count or block size.".into());
    }
    let blocks = sample_count.div_ceil(DSF_BLOCK_BYTES * 8);
    let expected_audio = blocks
        .checked_mul(DSF_BLOCK_BYTES)
        .and_then(|v| v.checked_mul(u64::from(channels)))
        .ok_or("DSF audio size overflow.")?;
    let chunk_size = le64(&header[84..92]);
    if &header[80..84] != b"data" || chunk_size < 12 || chunk_size - 12 != expected_audio {
        return Err("DSF data chunk does not match sample count and padding.".into());
    }
    let audio_end = 92u64
        .checked_add(expected_audio)
        .ok_or("DSF data size overflow.")?;
    if audio_end > length {
        return Err("Truncated DSF audio data.".into());
    }
    let metadata_offset = le64(&header[20..28]);
    let metadata = if metadata_offset == 0 {
        if audio_end != length {
            return Err("Unexpected trailing DSF data.".into());
        }
        None
    } else {
        if metadata_offset != audio_end || metadata_offset >= length {
            return Err("Invalid DSF ID3 offset.".into());
        }
        Some((metadata_offset, length - metadata_offset))
    };
    Ok(DsdInfo {
        channels: channels as u16,
        sample_rate,
        sample_count,
        bit_order,
        metadata,
        layout: Layout::Dsf,
        audio_offset: 92,
    })
}

fn inspect_dff(file: &mut (impl Read + Seek), length: u64) -> Result<DsdInfo, String> {
    let mut root = [0u8; 16];
    file.read_exact(&mut root)
        .map_err(|error| format!("Truncated DFF header: {error}"))?;
    if &root[0..4] != b"FRM8"
        || &root[12..16] != b"DSD "
        || be64(&root[4..12]).checked_add(12) != Some(length)
    {
        return Err("Invalid DFF form or declared file size.".into());
    }
    let mut sample_rate = None;
    let mut channels = None;
    let mut compression = None;
    let mut audio = None;
    let mut metadata = None;
    let mut saw_version = false;
    let mut chunk_count = 0;
    let mut offset = 16u64;
    while offset < length {
        chunk_count += 1;
        if chunk_count > MAX_HEADER_CHUNKS {
            return Err("Too many DFF chunks.".into());
        }
        let (id, body, size, next) = read_chunk(file, offset, length)?;
        match &id {
            b"FVER" => {
                if saw_version || size != 4 {
                    return Err("Invalid DFF version chunk.".into());
                }
                let mut version = [0; 4];
                read_at(file, body, &mut version)?;
                if version != [1, 5, 0, 0] {
                    return Err("Unsupported DFF format version.".into());
                }
                saw_version = true;
            }
            b"PROP" => {
                if size < 4 {
                    return Err("Invalid DFF property chunk.".into());
                }
                file.seek(SeekFrom::Start(body))
                    .map_err(|e| e.to_string())?;
                let mut kind = [0; 4];
                file.read_exact(&mut kind).map_err(|e| e.to_string())?;
                if &kind != b"SND " {
                    return Err("Unsupported DFF property type.".into());
                }
                let mut inner = body + 4;
                while inner < body + size {
                    chunk_count += 1;
                    if chunk_count > MAX_HEADER_CHUNKS {
                        return Err("Too many DFF property chunks.".into());
                    }
                    let (sub_id, sub_body, sub_size, sub_next) =
                        read_chunk(file, inner, body + size)?;
                    match &sub_id {
                        b"FS  " => {
                            if sample_rate.is_some() || sub_size != 4 {
                                return Err("Invalid DFF sample rate chunk.".into());
                            }
                            let mut bytes = [0; 4];
                            read_at(file, sub_body, &mut bytes)?;
                            sample_rate = Some(u32::from_be_bytes(bytes));
                        }
                        b"CHNL" => {
                            if channels.is_some() || sub_size < 2 {
                                return Err("Invalid DFF channel chunk.".into());
                            }
                            let mut bytes = [0; 2];
                            read_at(file, sub_body, &mut bytes)?;
                            let count = u16::from_be_bytes(bytes);
                            if count == 0
                                || count > MAX_CHANNELS
                                || sub_size != 2 + u64::from(count) * 4
                            {
                                return Err("Unsupported DFF channel layout.".into());
                            }
                            let mut ids = [0u8; 24];
                            read_at(file, sub_body + 2, &mut ids[..usize::from(count) * 4])?;
                            let layout = &ids[..usize::from(count) * 4];
                            let known = match count {
                                1 => layout == b"C   ",
                                2 => layout == b"SLFTSRGT",
                                5 => layout == b"MLFTMRGTC   LS  RS  ",
                                6 => layout == b"MLFTMRGTC   LFE LS  RS  ",
                                _ => false,
                            };
                            if !known {
                                return Err("Unsupported DFF speaker assignment or order.".into());
                            }
                            channels = Some(count);
                        }
                        b"CMPR" => {
                            if compression.is_some() || sub_size < 4 {
                                return Err("Invalid DFF compression chunk.".into());
                            }
                            let mut bytes = [0; 4];
                            read_at(file, sub_body, &mut bytes)?;
                            compression = Some(bytes);
                        }
                        _ => {}
                    }
                    inner = sub_next;
                }
            }
            b"DSD " => {
                if audio.is_some() {
                    return Err("Multiple DFF audio chunks.".into());
                }
                audio = Some((body, size));
            }
            b"DST " => return Err("DST-compressed DFF audio is unsupported.".into()),
            b"ID3 " => {
                if metadata.is_some() {
                    return Err("Multiple DFF ID3 chunks.".into());
                }
                metadata = Some((body, size));
            }
            _ => {}
        }
        offset = next;
    }
    if !saw_version {
        return Err("Missing DFF version chunk.".into());
    }
    let sample_rate = sample_rate.ok_or("Missing DFF sample rate.")?;
    validate_rate(sample_rate)?;
    let channels = channels.ok_or("Missing DFF channels.")?;
    if compression != Some(*b"DSD ") {
        return Err("Unsupported DFF compression (only raw DSD).".into());
    }
    let (audio_offset, audio_bytes) = audio.ok_or("Missing DFF audio chunk.")?;
    if audio_bytes == 0 || audio_bytes % u64::from(channels) != 0 {
        return Err("DFF audio length is not channel-aligned.".into());
    }
    let sample_count = (audio_bytes / u64::from(channels))
        .checked_mul(8)
        .ok_or("DFF sample count overflow.")?;
    Ok(DsdInfo {
        channels,
        sample_rate,
        sample_count,
        bit_order: BitOrder::MostFirst,
        metadata,
        layout: Layout::Dff,
        audio_offset,
    })
}

fn read_chunk(
    file: &mut (impl Read + Seek),
    offset: u64,
    limit: u64,
) -> Result<([u8; 4], u64, u64, u64), String> {
    let body = offset.checked_add(12).ok_or("DFF chunk offset overflow.")?;
    if body > limit {
        return Err("Truncated DFF chunk header.".into());
    }
    let mut header = [0; 12];
    read_at(file, offset, &mut header)?;
    let size = be64(&header[4..12]);
    let padded = size
        .checked_add(size & 1)
        .ok_or("DFF chunk size overflow.")?;
    let next = body
        .checked_add(padded)
        .ok_or("DFF chunk offset overflow.")?;
    if next > limit {
        return Err("Truncated DFF chunk.".into());
    }
    Ok((header[..4].try_into().unwrap(), body, size, next))
}

fn read_at(file: &mut (impl Read + Seek), offset: u64, buffer: &mut [u8]) -> Result<(), String> {
    file.seek(SeekFrom::Start(offset))
        .map_err(|e| e.to_string())?;
    file.read_exact(buffer)
        .map_err(|e| format!("DSD read failed at {offset}: {e}"))
}

fn validate_rate(rate: u32) -> Result<(), String> {
    if [2_822_400, 5_644_800, 11_289_600, 22_579_200].contains(&rate) {
        Ok(())
    } else {
        Err(format!("Unsupported DSD sample rate {rate}."))
    }
}

fn le32(value: &[u8]) -> u32 {
    u32::from_le_bytes(value.try_into().unwrap())
}
fn le64(value: &[u8]) -> u64 {
    u64::from_le_bytes(value.try_into().unwrap())
}
fn be64(value: &[u8]) -> u64 {
    u64::from_be_bytes(value.try_into().unwrap())
}

pub(crate) struct DsdByteReader {
    file: File,
    info: DsdInfo,
    frame_byte_index: u64,
    block_start: u64,
    block_frames: usize,
    block: Vec<u8>,
}

impl DsdByteReader {
    pub fn open(path: &Path, info: DsdInfo) -> Result<Self, String> {
        let file = File::open(path).map_err(|e| e.to_string())?;
        Ok(Self {
            file,
            info,
            frame_byte_index: 0,
            block_start: u64::MAX,
            block_frames: 0,
            block: Vec::new(),
        })
    }

    pub fn seek_byte(&mut self, byte_index: u64) -> Result<(), String> {
        if byte_index > self.info.bytes_per_channel() {
            return Err("DSD seek beyond end.".into());
        }
        self.frame_byte_index = byte_index;
        self.block_start = u64::MAX;
        self.block_frames = 0;
        Ok(())
    }

    pub fn next_frame(&mut self, out: &mut [u8]) -> Result<Option<usize>, String> {
        if self.frame_byte_index >= self.info.bytes_per_channel() {
            return Ok(None);
        }
        let channels = usize::from(self.info.channels);
        if out.len() < channels {
            return Err("Insufficient DSD output buffer.".into());
        }
        if self.block_start == u64::MAX
            || self.frame_byte_index >= self.block_start + self.block_frames as u64
        {
            self.refill()?;
        }
        let i = (self.frame_byte_index - self.block_start) as usize;
        match self.info.layout {
            Layout::Dsf => {
                for (channel, sample) in out[..channels].iter_mut().enumerate() {
                    *sample = self.block[channel * DSF_BLOCK_BYTES as usize + i];
                }
            }
            Layout::Dff => {
                out[..channels].copy_from_slice(&self.block[i * channels..(i + 1) * channels])
            }
        }
        self.frame_byte_index += 1;
        let valid_bits = if self.frame_byte_index == self.info.bytes_per_channel() {
            let remainder = (self.info.sample_count % 8) as usize;
            if remainder == 0 {
                8
            } else {
                remainder
            }
        } else {
            8
        };
        Ok(Some(valid_bits))
    }

    fn refill(&mut self) -> Result<(), String> {
        let channels = usize::from(self.info.channels);
        match self.info.layout {
            Layout::Dsf => {
                let block_index = self.frame_byte_index / DSF_BLOCK_BYTES;
                self.block_start = block_index * DSF_BLOCK_BYTES;
                self.block_frames = DSF_BLOCK_BYTES as usize;
                let offset =
                    self.info.audio_offset + block_index * DSF_BLOCK_BYTES * channels as u64;
                self.block.resize(DSF_BLOCK_BYTES as usize * channels, 0);
                read_at(&mut self.file, offset, &mut self.block)?;
            }
            Layout::Dff => {
                self.block_start = self.frame_byte_index;
                self.block_frames =
                    (self.info.bytes_per_channel() - self.frame_byte_index).min(4096) as usize;
                let offset = self.info.audio_offset + self.frame_byte_index * channels as u64;
                self.block.resize(self.block_frames * channels, 0);
                read_at(&mut self.file, offset, &mut self.block)?;
            }
        }
        Ok(())
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::{fs, path::PathBuf};

    pub(crate) fn temp_path(extension: &str) -> PathBuf {
        std::env::temp_dir().join(format!(
            "ofplayer-dsd-{}.{}",
            uuid::Uuid::new_v4(),
            extension
        ))
    }

    pub(crate) fn dsf_bytes(rate: u32, sample_count: u64, channels: &[Vec<u8>]) -> Vec<u8> {
        let channel_count = channels.len() as u32;
        let blocks = sample_count.div_ceil(4096 * 8);
        let audio_bytes = blocks * 4096 * u64::from(channel_count);
        let total = 92 + audio_bytes;
        let mut out = Vec::with_capacity(total as usize);
        out.extend_from_slice(b"DSD ");
        out.extend_from_slice(&28u64.to_le_bytes());
        out.extend_from_slice(&total.to_le_bytes());
        out.extend_from_slice(&0u64.to_le_bytes());
        out.extend_from_slice(b"fmt ");
        out.extend_from_slice(&52u64.to_le_bytes());
        out.extend_from_slice(&1u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&channel_count.to_le_bytes());
        out.extend_from_slice(&channel_count.to_le_bytes());
        out.extend_from_slice(&rate.to_le_bytes());
        out.extend_from_slice(&1u32.to_le_bytes());
        out.extend_from_slice(&sample_count.to_le_bytes());
        out.extend_from_slice(&4096u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(b"data");
        out.extend_from_slice(&(12 + audio_bytes).to_le_bytes());
        assert_eq!(out.len(), 92);
        for block in 0..blocks as usize {
            for channel in channels {
                let start = block * 4096;
                let end = (start + 4096).min(channel.len());
                if start < end {
                    out.extend_from_slice(&channel[start..end]);
                }
                let padded_len = out.len() + 4096 - end.saturating_sub(start);
                out.resize(padded_len, 0);
            }
        }
        out
    }

    fn chunk(id: &[u8; 4], data: &[u8]) -> Vec<u8> {
        let mut bytes = Vec::new();
        bytes.extend_from_slice(id);
        bytes.extend_from_slice(&(data.len() as u64).to_be_bytes());
        bytes.extend_from_slice(data);
        if !data.len().is_multiple_of(2) {
            bytes.push(0);
        }
        bytes
    }

    pub(crate) fn dff_bytes(rate: u32, audio: &[u8]) -> Vec<u8> {
        let mut prop = b"SND ".to_vec();
        prop.extend(chunk(b"FS  ", &rate.to_be_bytes()));
        prop.extend(chunk(b"CHNL", b"\0\x02SLFTSRGT"));
        prop.extend(chunk(b"CMPR", b"DSD \x00"));
        let mut body = b"DSD ".to_vec();
        body.extend(chunk(b"FVER", &[1, 5, 0, 0]));
        body.extend(chunk(b"PROP", &prop));
        body.extend(chunk(b"DSD ", audio));
        let mut bytes = b"FRM8".to_vec();
        bytes.extend_from_slice(&(body.len() as u64).to_be_bytes());
        bytes.extend(body);
        bytes
    }

    #[test]
    fn dsf_declared_samples_padding_and_bit_order_are_checked() {
        let path = temp_path("dsf");
        let left = vec![0x01; 4097];
        let mut right = vec![0x80; 4097];
        right[4096] = 0x10;
        let mut bytes = dsf_bytes(2_822_400, 4097 * 8 - 3, &[left, right]);
        fs::write(&path, &bytes).unwrap();
        let info = inspect(&path).unwrap();
        assert_eq!(info.sample_count, 4097 * 8 - 3);
        assert_eq!(info.bit_order, BitOrder::LeastFirst);
        let mut reader = DsdByteReader::open(&path, info).unwrap();
        reader.seek_byte(4096).unwrap();
        let mut frame = [0; 2];
        assert_eq!(reader.next_frame(&mut frame).unwrap(), Some(5));
        assert_eq!(frame, [0x01, 0x10]);
        bytes[92 + 8192 + 1] = 1;
        bytes[92 + 8192] = 0xe1;
        fs::write(&path, &bytes).unwrap();
        assert!(
            inspect(&path).is_ok(),
            "Unused padding is bounded by sample_count"
        );
        bytes[92 + 8192 + 1] = 0;
        bytes[92 + 8192] = 0x01;
        bytes[76] = 1;
        fs::write(&path, &bytes).unwrap();
        assert!(inspect(&path).unwrap_err().contains("header"));
        bytes[76] = 0;
        bytes[64..72].copy_from_slice(&(4096u64 * 8 * 3).to_le_bytes());
        fs::write(&path, &bytes).unwrap();
        assert!(inspect(&path).unwrap_err().contains("data chunk"));
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn dff_accepts_uncompressed_canonical_stereo_and_rejects_bad_layout() {
        let path = temp_path("dff");
        let mut bytes = dff_bytes(5_644_800, &[0x80, 0x01, 0x40, 0x02]);
        fs::write(&path, &bytes).unwrap();
        let info = inspect(&path).unwrap();
        assert_eq!((info.sample_rate, info.sample_count), (5_644_800, 16));
        let mut reader = DsdByteReader::open(&path, info).unwrap();
        let mut frame = [0; 2];
        assert_eq!(reader.next_frame(&mut frame).unwrap(), Some(8));
        assert_eq!(frame, [0x80, 0x01]);
        assert_eq!(reader.next_frame(&mut frame).unwrap(), Some(8));
        assert_eq!(frame, [0x40, 0x02]);
        let speaker = bytes.windows(8).position(|x| x == b"SLFTSRGT").unwrap();
        bytes[speaker..speaker + 8].copy_from_slice(b"SRGTSLFT");
        fs::write(&path, &bytes).unwrap();
        assert!(inspect(&path).unwrap_err().contains("speaker"));
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn dff_odd_audio_and_truncated_chunk_fail_closed() {
        let path = temp_path("dff");
        let bytes = dff_bytes(2_822_400, &[0x01, 0x02, 0x03]);
        fs::write(&path, &bytes).unwrap();
        assert!(inspect(&path).unwrap_err().contains("channel-aligned"));
        fs::write(&path, &bytes[..bytes.len() - 1]).unwrap();
        assert!(inspect(&path).is_err());
        fs::remove_file(path).unwrap();
    }
}
