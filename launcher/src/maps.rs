//! Verified, cached delivery of large custom map VPKs.
//!
//! Recipes only name maps such as `dl_harbor` (~540 MiB); players download them from `GameBanana`.
//! On a cache miss, the launcher downloads the pinned archive over HTTPS, checks its SHA-256,
//! extracts the map from Inno Setup's LZMA2 stream in pure Rust (never executing the
//! installer), checks the map's SHA-256 and stores it in a content-addressed cache. It then
//! hardlinks or copies it to `<game_dir>/citadel/glutenic_mod/maps/<map_id>.vpk`.

use std::fs::{self, File, OpenOptions};
use std::io::{self, BufRead, BufReader, Read, Seek, SeekFrom, Write};
use std::ops::Range;
use std::path::{Path, PathBuf};

use lzma_rust2::Lzma2Reader;
use rune_deflate::{Crc32, Decoder, Format};
use sha2::{Digest, Sha256};
use thiserror::Error;

use crate::fsutil::cache_dir;
use crate::gameinfo::GLUTENIC_MOD_DIR;
use crate::http::{self, CancelToken, HttpError};

const MAX_MAP_SIZE: u64 = 2 * 1024 * 1024 * 1024;
const MAX_INSTALLER_SIZE: usize = 1024 * 1024 * 1024;
const MAX_ZIP_DIRECTORY_SIZE: u64 = 16 * 1024 * 1024;
const PROGRESS_STEP: u64 = 1024 * 1024;
const IO_BUFFER_SIZE: usize = 65_536;
const VPK_V2_MAGIC: &[u8; 8] = b"\x34\x12\xaa\x55\x02\x00\x00\x00";
const ZLB_MAGIC: u32 = u32::from_be_bytes(*b"zlb\x1a");
const INNO_CLIENT_EXE: &str = "Client-Setup.exe";

/// One external map that a recipe names.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MapEntry {
    pub id: String,
    pub version: String,
    pub size_bytes: u64,
    pub sha256: [u8; 32],
    pub archive_size_bytes: u64,
    pub archive_sha256: [u8; 32],
    pub download_url: String,
}

impl MapEntry {
    /// Lowercase hex SHA-256 of the extracted VPK, used to key the persistent cache.
    #[must_use]
    pub fn sha256_hex(&self) -> String {
        encode_hex(&self.sha256)
    }

    /// Whether the ID is safe as a file name and the sizes are within limits.
    pub(crate) fn is_valid(&self) -> bool {
        let safe = |b: u8| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_';
        let sizes = [self.size_bytes, self.archive_size_bytes];
        (1..=32).contains(&self.id.len())
            && self.id.bytes().all(safe)
            && sizes.iter().all(|size| (1..=MAX_MAP_SIZE).contains(size))
    }

    fn download_error(&self, reason: String) -> MapError {
        MapError::Download {
            map_id: self.id.clone(),
            reason,
        }
    }

    fn extract_error(&self, reason: &'static str) -> MapError {
        MapError::Extract {
            map_id: self.id.clone(),
            reason,
        }
    }

    fn integrity_error(&self) -> MapError {
        MapError::Integrity {
            map_id: self.id.clone(),
        }
    }
}

/// Progress updates while fetching and extracting a custom map into the local cache.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MapStage {
    Downloading { received: u64, total: u64 },
    Extracting { written: u64, total: u64 },
}

/// Progress callback; an error stops the transfer.
pub type OnProgress<'a> = dyn FnMut(MapStage) -> Result<(), MapError> + 'a;

/// A map that has already been verified on disk in the persistent cache.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VerifiedMap {
    pub entry: MapEntry,
    pub cached_path: PathBuf,
}

/// Errors from validating, caching, downloading, extracting, or installing map assets.
#[derive(Debug, Error)]
pub enum MapError {
    #[error("not a Deadlock game folder: {0}")]
    NotAGameDir(PathBuf),
    #[error("map '{map_id}' failed integrity verification")]
    Integrity { map_id: String },
    #[error("map '{map_id}' download failed: {reason}")]
    Download { map_id: String, reason: String },
    #[error("map '{map_id}' archive extraction failed: {reason}")]
    Extract {
        map_id: String,
        reason: &'static str,
    },
    #[error("map download cancelled")]
    Cancelled,
    #[error("map file error at {path}: {source}")]
    Io {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
}

/// Tag an I/O error with the path it happened at.
fn at(path: &Path) -> impl Fn(io::Error) -> MapError {
    move |source| MapError::Io {
        path: path.to_path_buf(),
        source,
    }
}

/// Persistent cache directory for downloaded custom maps (survives `Restore Vanilla`).
#[must_use]
pub fn default_cache_dir() -> PathBuf {
    std::env::var_os("GLUTENIC_MAP_CACHE_DIR")
        .filter(|value| !value.is_empty())
        .map_or_else(|| cache_dir().join("maps"), PathBuf::from)
}

/// Content-addressed cache path for a verified map VPK version.
#[must_use]
pub fn cached_map_path(cache_root: &Path, entry: &MapEntry) -> PathBuf {
    cache_root
        .join(&entry.id)
        .join(format!("{}.vpk", entry.sha256_hex()))
}

/// Managed maps directory inside `<game_dir>/citadel/glutenic_mod/maps/`.
#[must_use]
pub fn installed_maps_dir(game_dir: &Path) -> PathBuf {
    game_dir.join("citadel").join(GLUTENIC_MOD_DIR).join("maps")
}

/// Active install path for a Glutenic-managed map inside `citadel/glutenic_mod/maps/`.
/// Never touches `<game_dir>/citadel/maps/`.
#[must_use]
pub fn installed_map_path(game_dir: &Path, map_id: &str) -> PathBuf {
    installed_maps_dir(game_dir).join(format!("{map_id}.vpk"))
}

/// Verify an existing file matches `expected_size` and `expected_sha256` without
/// loading the whole file into memory.
pub fn verify_file_streaming(
    path: &Path,
    expected_size: u64,
    expected_sha256: &[u8; 32],
) -> Result<bool, MapError> {
    match fs::metadata(path) {
        Ok(meta) if meta.is_file() && meta.len() == expected_size => {}
        Err(error) if error.kind() != io::ErrorKind::NotFound => return Err(at(path)(error)),
        _ => return Ok(false),
    }
    let mut hasher = Sha256::new();
    let file = File::open(path).map_err(at(path))?;
    copy_chunks(file, &mut io::sink(), path, |chunk, _| {
        hasher.update(chunk);
        Ok(())
    })?;
    Ok(hasher.finalize().as_slice() == expected_sha256)
}

/// Check the persistent cache (and active game folder) for a verified copy of `entry`.
pub fn find_verified_in_cache_or_game(
    cache_root: &Path,
    game_dir: &Path,
    entry: &MapEntry,
) -> Result<Option<PathBuf>, MapError> {
    let cached = cached_map_path(cache_root, entry);
    if verify_file_streaming(&cached, entry.size_bytes, &entry.sha256)? {
        return Ok(Some(cached));
    }
    let installed = installed_map_path(game_dir, &entry.id);
    if verify_file_streaming(&installed, entry.size_bytes, &entry.sha256)? {
        place_file(&installed, &cached)?;
        return Ok(Some(cached));
    }
    Ok(None)
}

/// Find a verified copy of the map, or download one.
pub(crate) fn obtain(
    cache_root: &Path,
    game_dir: &Path,
    entry: MapEntry,
    cancel: &CancelToken,
    on_progress: &mut OnProgress<'_>,
) -> Result<VerifiedMap, MapError> {
    if let Some(map) = find(cache_root, game_dir, &entry)? {
        return Ok(map);
    }
    let cached_path = download_and_extract_map(cache_root, &entry, cancel, on_progress)?;
    Ok(VerifiedMap { entry, cached_path })
}

/// Find a verified copy of the map without downloading one.
pub(crate) fn find(
    cache_root: &Path,
    game_dir: &Path,
    entry: &MapEntry,
) -> Result<Option<VerifiedMap>, MapError> {
    let found = find_verified_in_cache_or_game(cache_root, game_dir, entry)?;
    Ok(found.map(|cached_path| VerifiedMap {
        entry: entry.clone(),
        cached_path,
    }))
}

/// Download the pinned map from `GameBanana` into the persistent cache.
///
/// Fetches only `Client-Setup.exe` when the host supports HTTP Range, otherwise the whole
/// archive. The installer is unpacked statically and never executed.
pub fn download_and_extract_map(
    cache_root: &Path,
    entry: &MapEntry,
    cancel: &CancelToken,
    on_progress: &mut OnProgress<'_>,
) -> Result<PathBuf, MapError> {
    let dest = cached_map_path(cache_root, entry);
    let dir = cache_root.join(&entry.id);
    fs::create_dir_all(&dir).map_err(at(&dir))?;
    let part = |kind: &str| dir.join(format!("{}.{kind}.part", encode_hex(&entry.archive_sha256)));
    let archive = part("archive");
    let archive_len = entry.archive_size_bytes;
    let is_archive = || verify_file_streaming(&archive, archive_len, &entry.archive_sha256);

    let remote = if is_archive()? {
        None
    } else {
        locate_installer(entry, |range| {
            let mut data = Vec::new();
            fetch_range(entry, range, cancel, &mut data, |_| Ok(()))?;
            Ok(data)
        })
        .ok()
    };
    let (source, member) = if let Some(member) = remote {
        let source = part("member");
        download_range(
            entry,
            member.offset..member.offset + member.compressed_size,
            &source,
            cancel,
            on_progress,
        )?;
        (
            source,
            ZipMember {
                offset: 0,
                ..member
            },
        )
    } else {
        if !is_archive()? {
            download_range(entry, 0..archive_len, &archive, cancel, on_progress)?;
            if !is_archive()? {
                let _ = fs::remove_file(&archive);
                return Err(entry.integrity_error());
            }
        }
        let member = locate_installer(entry, |range| {
            let mut data = Vec::new();
            let mut file = File::open(&archive).map_err(at(&archive))?;
            file.seek(SeekFrom::Start(range.start))
                .map_err(at(&archive))?;
            file.take(range.end - range.start)
                .read_to_end(&mut data)
                .map_err(at(&archive))?;
            Ok(data)
        })?;
        (archive, member)
    };
    let extracted = extract_vpk(&source, member, entry, &dest, on_progress);
    // A cancelled extraction starts again from the complete download.
    if !matches!(extracted, Err(MapError::Cancelled)) {
        let _ = fs::remove_file(&source);
    }
    extracted?;
    prune_old_cached_versions(cache_root, entry);
    Ok(dest)
}

/// Stream exactly this byte range of the pinned archive into `sink`.
fn fetch_range(
    entry: &MapEntry,
    range: Range<u64>,
    cancel: &CancelToken,
    sink: &mut impl Write,
    mut received: impl FnMut(u64) -> Result<(), MapError>,
) -> Result<(), MapError> {
    let len = range.end - range.start;
    let failed = |error| match error {
        HttpError::Cancelled => MapError::Cancelled,
        HttpError::Start(_) | HttpError::Status(_) | HttpError::Connection(_) | HttpError::Size => {
            entry.download_error(error.to_string())
        }
    };
    let bytes = format!("{}-{}", range.start, range.end - 1);
    let options = ["--location", "--range", &bytes];
    let mut download = http::start(&entry.download_url, len, &options, cancel).map_err(failed)?;
    let url = Path::new(&entry.download_url);
    let copied = copy_chunks(download.by_ref().take(len + 1), sink, url, |_, total| {
        received(total)
    });
    let finished = download.finish();
    let copied = copied?;
    finished.map_err(failed)?;
    if copied == len {
        Ok(())
    } else {
        Err(failed(HttpError::Size))
    }
}

/// Download a byte range to `dest`, resuming a partial file.
fn download_range(
    entry: &MapEntry,
    range: Range<u64>,
    dest: &Path,
    cancel: &CancelToken,
    on_progress: &mut OnProgress<'_>,
) -> Result<(), MapError> {
    let total = range.end - range.start;
    let mut have = fs::metadata(dest).map_or(0, |meta| meta.len());
    if have > total {
        fs::remove_file(dest).map_err(at(dest))?;
        have = 0;
    }
    on_progress(MapStage::Downloading {
        received: have,
        total,
    })?;
    if have == total {
        return Ok(());
    }
    let mut file = OpenOptions::new()
        .create(true)
        .append(true)
        .open(dest)
        .map_err(at(dest))?;
    let mut next = 0;
    fetch_range(
        entry,
        range.start + have..range.end,
        cancel,
        &mut file,
        |copied| {
            if copied < next {
                return Ok(());
            }
            next = copied + PROGRESS_STEP;
            on_progress(MapStage::Downloading {
                received: have + copied,
                total,
            })
        },
    )
}

/// Copy everything, showing each chunk and the running total to `seen`.
fn copy_chunks(
    mut reader: impl Read,
    writer: &mut impl Write,
    path: &Path,
    mut seen: impl FnMut(&[u8], u64) -> Result<(), MapError>,
) -> Result<u64, MapError> {
    let mut buf = vec![0_u8; IO_BUFFER_SIZE];
    let mut total = 0_u64;
    loop {
        let read = match reader.read(&mut buf) {
            Ok(0) => return Ok(total),
            Ok(read) => read,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            Err(error) => return Err(at(path)(error)),
        };
        writer.write_all(&buf[..read]).map_err(at(path))?;
        total += read as u64;
        seen(&buf[..read], total)?;
    }
}

/// Where the Inno Setup installer sits inside a ZIP file.
#[derive(Clone, Copy)]
struct ZipMember {
    method: u16,
    crc32: u32,
    compressed_size: u64,
    uncompressed_size: u64,
    offset: u64,
}

const fn le16(bytes: &[u8], pos: usize) -> u16 {
    u16::from_le_bytes([bytes[pos], bytes[pos + 1]])
}

const fn le32(bytes: &[u8], pos: usize) -> u32 {
    u32::from_le_bytes([bytes[pos], bytes[pos + 1], bytes[pos + 2], bytes[pos + 3]])
}

/// Find `Client-Setup.exe` from the ZIP directory, reading only the parts it needs.
fn locate_installer(
    entry: &MapEntry,
    mut read_at: impl FnMut(Range<u64>) -> Result<Vec<u8>, MapError>,
) -> Result<ZipMember, MapError> {
    let invalid = || entry.extract_error("invalid ZIP archive");
    let file_len = entry.archive_size_bytes;
    let tail = read_at(file_len.saturating_sub(65_557)..file_len)?;
    let end = tail
        .windows(22)
        .rfind(|window| window.starts_with(b"PK\x05\x06"))
        .ok_or_else(invalid)?;
    let (size, offset) = (u64::from(le32(end, 12)), u64::from(le32(end, 16)));
    if size == 0 || size > MAX_ZIP_DIRECTORY_SIZE || offset + size > file_len {
        return Err(invalid());
    }
    let directory = read_at(offset..offset + size)?;
    let mut rest = directory.as_slice();
    while rest.len() >= 46 && rest.starts_with(b"PK\x01\x02") {
        let name_end = 46 + usize::from(le16(rest, 28));
        let next = name_end + usize::from(le16(rest, 30)) + usize::from(le16(rest, 32));
        if rest.get(46..name_end) == Some(INNO_CLIENT_EXE.as_bytes()) {
            let header_offset = u64::from(le32(rest, 42));
            let header = read_at(header_offset..header_offset + 30)?;
            if header.len() != 30 || !header.starts_with(b"PK\x03\x04") {
                return Err(invalid());
            }
            let names = u64::from(le16(&header, 26)) + u64::from(le16(&header, 28));
            let member = ZipMember {
                method: le16(rest, 10),
                crc32: le32(rest, 16),
                compressed_size: u64::from(le32(rest, 20)),
                uncompressed_size: u64::from(le32(rest, 24)),
                offset: header_offset + 30 + names,
            };
            let fits = member.offset + member.compressed_size <= file_len;
            return if fits && member.compressed_size > 0 {
                Ok(member)
            } else {
                Err(invalid())
            };
        }
        rest = rest.get(next..).ok_or_else(invalid)?;
    }
    Err(entry.extract_error("ZIP archive does not contain the installer"))
}

/// Unpack the installer from `source`, then the verified VPK from the installer.
fn extract_vpk(
    source: &Path,
    member: ZipMember,
    entry: &MapEntry,
    dest: &Path,
    on_progress: &mut OnProgress<'_>,
) -> Result<(), MapError> {
    on_progress(MapStage::Extracting {
        written: 0,
        total: entry.size_bytes,
    })?;
    let installer = dest.with_extension("client_setup.exe.tmp");
    let vpk = dest.with_extension("vpk.extract.tmp");
    let result = unpack_installer(source, member, entry, &installer)
        .and_then(|()| extract_vpk_from_installer(&installer, entry, &vpk, on_progress))
        .and_then(|()| fs::rename(&vpk, dest).map_err(at(dest)));
    let _ = fs::remove_file(&installer);
    let _ = fs::remove_file(&vpk);
    result
}

fn unpack_installer(
    source: &Path,
    member: ZipMember,
    entry: &MapEntry,
    dest: &Path,
) -> Result<(), MapError> {
    let limit = usize::try_from(member.uncompressed_size)
        .ok()
        .filter(|size| *size <= MAX_INSTALLER_SIZE)
        .ok_or_else(|| entry.extract_error("installer exceeds size limit"))?;
    let mut file = File::open(source).map_err(at(source))?;
    file.seek(SeekFrom::Start(member.offset))
        .map_err(at(source))?;
    let packed = file.take(member.compressed_size);
    let mut out = File::create(dest).map_err(at(dest))?;
    let mut crc = Crc32::new();
    let mut check = |chunk: &[u8], _| {
        crc.update(chunk);
        Ok(())
    };
    let written = match member.method {
        0 => copy_chunks(packed, &mut out, dest, &mut check)?,
        8 => {
            let decoder = Decoder::with_limit(packed, Format::Raw, limit);
            copy_chunks(decoder, &mut out, dest, &mut check)?
        }
        _ => return Err(entry.extract_error("unsupported ZIP compression method")),
    };
    if written != member.uncompressed_size || crc.checksum() != member.crc32 {
        return Err(entry.extract_error("installer CRC or size mismatch"));
    }
    Ok(())
}

const fn lzma2_dict_size(prop: u8) -> u32 {
    if prop >= 40 {
        return u32::MAX;
    }
    (2 | (prop as u32 & 1)) << (prop / 2 + 11)
}

/// Offsets just past every Inno Setup `zlb\x1a` marker, with its LZMA2 dictionary property.
fn find_zlb_streams(installer: &Path) -> Result<Vec<(u64, u8)>, MapError> {
    let file = File::open(installer).map_err(at(installer))?;
    let mut reader = BufReader::with_capacity(IO_BUFFER_SIZE, file);
    let mut streams = Vec::new();
    let (mut window, mut pos) = (0_u32, 0_u64);
    loop {
        let chunk = reader.fill_buf().map_err(at(installer))?;
        let len = chunk.len();
        if len == 0 {
            return Ok(streams);
        }
        for &byte in chunk {
            pos += 1;
            if window == ZLB_MAGIC && byte <= 40 {
                streams.push((pos, byte));
            }
            window = window << 8 | u32::from(byte);
        }
        reader.consume(len);
    }
}

fn extract_vpk_from_installer(
    installer: &Path,
    entry: &MapEntry,
    dest: &Path,
    on_progress: &mut OnProgress<'_>,
) -> Result<(), MapError> {
    let name = format!("maps/{}", entry.id);
    for (offset, prop) in find_zlb_streams(installer)? {
        let mut file = File::open(installer).map_err(at(installer))?;
        file.seek(SeekFrom::Start(offset)).map_err(at(installer))?;
        let reader = BufReader::with_capacity(IO_BUFFER_SIZE, file);
        let mut reader = Lzma2Reader::new(reader, lzma2_dict_size(prop), None);
        let mut head = Vec::new();
        let is_map = reader.by_ref().take(128).read_to_end(&mut head).is_ok()
            && head.starts_with(VPK_V2_MAGIC)
            && head
                .windows(name.len())
                .any(|window| window == name.as_bytes());
        if !is_map {
            continue;
        }
        let mut out = File::create(dest).map_err(at(dest))?;
        let mut hasher = Sha256::new();
        let mut next = 0;
        let total = entry.size_bytes;
        let packed = head.chain(reader).take(total + 1);
        let written = copy_chunks(packed, &mut out, dest, |chunk, written| {
            hasher.update(chunk);
            if written < next {
                return Ok(());
            }
            next = written + PROGRESS_STEP;
            on_progress(MapStage::Extracting { written, total })
        })?;
        if written != total || hasher.finalize().as_slice() != entry.sha256 {
            return Err(entry.integrity_error());
        }
        return Ok(());
    }
    Err(entry.extract_error("could not locate the map VPK in the installer"))
}

fn prune_old_cached_versions(cache_root: &Path, keep: &MapEntry) {
    let dir = cache_root.join(&keep.id);
    let keep_name = format!("{}.vpk", keep.sha256_hex());
    let Ok(entries) = fs::read_dir(&dir) else {
        return;
    };
    for item in entries.flatten() {
        let name = item.file_name();
        if name.to_string_lossy() != keep_name {
            let _ = fs::remove_file(item.path());
        }
    }
}

/// Install verified maps from the persistent cache into `<game_dir>/citadel/glutenic_mod/maps/`.
/// Removes maps that the last server needed and this one does not.
pub fn install_verified_maps(game_dir: &Path, maps: &[VerifiedMap]) -> Result<(), MapError> {
    if !game_dir.join("citadel").is_dir() {
        return Err(MapError::NotAGameDir(game_dir.to_path_buf()));
    }
    for VerifiedMap { entry, cached_path } in maps {
        let target = installed_map_path(game_dir, &entry.id);
        if verify_file_streaming(&target, entry.size_bytes, &entry.sha256)? {
            continue;
        }
        if !verify_file_streaming(cached_path, entry.size_bytes, &entry.sha256)? {
            return Err(entry.integrity_error());
        }
        place_file(cached_path, &target)?;
    }
    for item in fs::read_dir(installed_maps_dir(game_dir))
        .into_iter()
        .flatten()
        .flatten()
    {
        let path = item.path();
        let known = maps
            .iter()
            .any(|map| installed_map_path(game_dir, &map.entry.id) == path);
        if !known && path.extension().is_some_and(|ext| ext == "vpk") {
            fs::remove_file(&path).map_err(at(&path))?;
        }
    }
    Ok(())
}

/// Remove only Glutenic-managed maps under `<game_dir>/citadel/glutenic_mod/maps/`.
/// Never touches `<game_dir>/citadel/maps/` or the persistent versioned cache.
pub fn remove_installed_maps(game_dir: &Path) -> Result<bool, io::Error> {
    let dir = installed_maps_dir(game_dir);
    let entries = match fs::read_dir(&dir) {
        Ok(entries) => entries,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
        Err(error) => return Err(error),
    };
    let mut removed_any = false;
    for item in entries {
        let item = item?;
        let path = item.path();
        let name = item.file_name();
        let name_str = name.to_string_lossy();
        if name_str.ends_with(".vpk") || name_str.ends_with(".glutenic.tmp") {
            match fs::remove_file(&path) {
                Ok(()) => removed_any = true,
                Err(error) if error.kind() == io::ErrorKind::NotFound => {}
                Err(error) => return Err(error),
            }
        }
    }
    match fs::remove_dir(&dir) {
        Ok(()) => {}
        Err(error)
            if error.kind() == io::ErrorKind::NotFound
                || error.kind() == io::ErrorKind::DirectoryNotEmpty => {}
        Err(error) => return Err(error),
    }
    Ok(removed_any)
}

/// Hardlink (or copy) `src` next to `dest`, then rename it into place.
fn place_file(src: &Path, dest: &Path) -> Result<(), MapError> {
    if let Some(parent) = dest.parent() {
        fs::create_dir_all(parent).map_err(at(parent))?;
    }
    let temp = dest.with_extension("vpk.glutenic.tmp");
    let _ = fs::remove_file(&temp);
    fs::hard_link(src, &temp)
        .or_else(|_| fs::copy(src, &temp).map(drop))
        .and_then(|()| fs::rename(&temp, dest))
        .map_err(|source| {
            let _ = fs::remove_file(&temp);
            at(dest)(source)
        })
}

pub(crate) fn encode_hex(bytes: &[u8]) -> String {
    use std::fmt::Write as _;
    bytes.iter().fold(String::new(), |mut out, byte| {
        let _ = write!(out, "{byte:02x}");
        out
    })
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    /// Encode raw uncompressed LZMA2 chunks (control byte `0x01`, big-endian len-1, payload, `0x00`).
    fn encode_uncompressed_lzma2(data: &[u8]) -> Vec<u8> {
        let mut out = Vec::new();
        for chunk in data.chunks(65_536) {
            out.push(0x01);
            let len_minus_one = u16::try_from(chunk.len() - 1).unwrap();
            out.extend_from_slice(&len_minus_one.to_be_bytes());
            out.extend_from_slice(chunk);
        }
        out.push(0x00);
        out
    }

    /// Build a minimal valid ZIP containing one Deflate-compressed entry.
    fn build_deflated_zip(name: &str, content: &[u8]) -> Vec<u8> {
        let mut crc = Crc32::new();
        crc.update(content);
        let packed = rune_deflate::compress_raw(content, 6);
        let len = |n: usize| u32::try_from(n).unwrap().to_le_bytes();
        // Version, flags, deflate, time, date, CRC, sizes and name length: shared by both headers.
        let mut common = vec![20, 0, 0, 0, 8, 0, 0, 0, 0, 0];
        common.extend(crc.checksum().to_le_bytes());
        common.extend(len(packed.len()));
        common.extend(len(content.len()));
        common.extend(len(name.len()));
        let mut zip = [b"PK\x03\x04", common.as_slice(), name.as_bytes(), &packed].concat();
        let directory = [
            b"PK\x01\x02\x14\x00",
            common.as_slice(),
            &[0; 14],
            name.as_bytes(),
        ]
        .concat();
        let offset = len(zip.len());
        zip.extend(&directory);
        zip.extend(b"PK\x05\x06\0\0\0\0\x01\0\x01\0");
        zip.extend(len(directory.len()));
        zip.extend(offset);
        zip.extend([0; 2]);
        zip
    }

    fn map_entry(version: &str, vpk: &[u8], archive: &[u8]) -> MapEntry {
        MapEntry {
            id: "dl_harbor".to_owned(),
            version: version.to_owned(),
            size_bytes: vpk.len() as u64,
            sha256: Sha256::digest(vpk).into(),
            archive_size_bytes: archive.len() as u64,
            archive_sha256: Sha256::digest(archive).into(),
            download_url: "https://gamebanana.com/dl/1865267".to_owned(),
        }
    }

    #[test]
    fn statically_extracts_verifies_caches_installs_and_restores_without_touching_user_maps() {
        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let game = temp.path().join("game");
        fs::create_dir_all(game.join("citadel").join("maps")).unwrap();

        // Pre-existing user map in citadel/maps/ must never be overwritten or deleted!
        let user_map = game.join("citadel").join("maps").join("dl_harbor.vpk");
        fs::write(&user_map, b"user-custom-harbor").unwrap();

        let mut synthetic_vpk = Vec::new();
        synthetic_vpk.extend_from_slice(VPK_V2_MAGIC);
        synthetic_vpk.extend_from_slice(b"synthetic-tree-maps/dl_harbor.vmap_c-payload");
        synthetic_vpk.extend(vec![0x5A_u8; 4096]);

        let mut synthetic_exe = b"MZ-fake-inno-setup-stub".to_vec();
        // Decoy non-VPK zlb stream first to verify scanner skips unrelated streams.
        synthetic_exe.extend_from_slice(b"zlb\x1a");
        synthetic_exe.push(0x14);
        synthetic_exe.extend_from_slice(&encode_uncompressed_lzma2(b"decoy-banner-png"));
        // Real VPK stream.
        synthetic_exe.extend_from_slice(b"zlb\x1a");
        synthetic_exe.push(0x14);
        synthetic_exe.extend_from_slice(&encode_uncompressed_lzma2(&synthetic_vpk));

        let zip_bytes = build_deflated_zip(INNO_CLIENT_EXE, &synthetic_exe);
        let zip_path = temp.path().join("dl_harbor_test.zip");
        fs::write(&zip_path, &zip_bytes).unwrap();

        let entry = map_entry("2.3", &synthetic_vpk, &zip_bytes);
        let member = locate_installer(&entry, |range| {
            let at = |pos| usize::try_from(pos).unwrap();
            Ok(zip_bytes[at(range.start)..at(range.end)].to_vec())
        })
        .unwrap();
        let cached = cached_map_path(&cache, &entry);
        fs::create_dir_all(cached.parent().unwrap()).unwrap();
        extract_vpk(&zip_path, member, &entry, &cached, &mut |_| Ok(())).unwrap();
        assert_eq!(fs::read(&cached).unwrap(), synthetic_vpk);

        // A tampered installer must fail verification and leave no output.
        let mut bad = zip_bytes;
        bad[usize::try_from(member.offset).unwrap()] ^= 0xff;
        let bad_path = temp.path().join("bad.zip");
        fs::write(&bad_path, &bad).unwrap();
        let bad_dest = temp.path().join("bad.vpk");
        assert!(extract_vpk(&bad_path, member, &entry, &bad_dest, &mut |_| Ok(())).is_err());
        assert!(!bad_dest.exists());

        // The complete download survives a cancelled extraction, so this needs no network.
        fs::remove_file(&cached).unwrap();
        let archive_name = format!("{}.archive.part", encode_hex(&entry.archive_sha256));
        let archive = cached.with_file_name(archive_name);
        fs::copy(&zip_path, &archive).unwrap();
        let get = |on_progress: &mut OnProgress<'_>| {
            let cancel = CancelToken::new();
            obtain(&cache, &game, entry.clone(), &cancel, on_progress)
        };
        let cancelled = get(&mut |stage| match stage {
            MapStage::Extracting { written: 1.., .. } => Err(MapError::Cancelled),
            MapStage::Extracting { .. } | MapStage::Downloading { .. } => Ok(()),
        });
        assert!(matches!(cancelled, Err(MapError::Cancelled)));
        assert!(archive.exists() && !cached.exists());
        assert_eq!(get(&mut |_| Ok(())).unwrap().cached_path, cached);
        assert!(!archive.exists());

        // Cache hit avoids any further download or extraction.
        assert_eq!(
            find_verified_in_cache_or_game(&cache, &game, &entry).unwrap(),
            Some(cached.clone())
        );

        let verified = VerifiedMap {
            entry,
            cached_path: cached.clone(),
        };
        let maps = std::slice::from_ref(&verified);
        install_verified_maps(&game, maps).unwrap();
        let other_server = installed_map_path(&game, "dl_other");
        fs::write(&other_server, b"other").unwrap();
        install_verified_maps(&game, maps).unwrap();
        assert!(!other_server.exists());
        assert_eq!(
            fs::read(installed_map_path(&game, "dl_harbor")).unwrap(),
            synthetic_vpk
        );

        // Restore Vanilla removes only citadel/glutenic_mod/maps/, leaving both
        // user's citadel/maps/dl_harbor.vpk AND the persistent cache untouched!
        assert!(remove_installed_maps(&game).unwrap());
        assert!(!installed_map_path(&game, "dl_harbor").exists());
        assert_eq!(fs::read(&user_map).unwrap(), b"user-custom-harbor");
        assert!(cached.is_file());
    }

    #[test]
    fn updating_map_version_prunes_superseded_cache_entry() {
        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let v2_bytes = b"harbor-v2.3-data";
        let v1 = map_entry("2.2", b"harbor-v2.2-data", b"zip");
        let v2 = map_entry("2.3", v2_bytes, b"zip");
        let old_path = cached_map_path(&cache, &v1);
        fs::create_dir_all(old_path.parent().unwrap()).unwrap();
        fs::write(&old_path, b"harbor-v2.2-data").unwrap();
        let new_path = cached_map_path(&cache, &v2);
        fs::write(&new_path, v2_bytes).unwrap();
        prune_old_cached_versions(&cache, &v2);

        assert!(!old_path.exists());
        assert!(new_path.is_file());
    }
}
