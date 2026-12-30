//! Reads files from a VPK v2 and writes self-contained ones. The C# version is `server/content/Vpk.cs`.

use std::collections::{BTreeMap, HashMap};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

use rune_deflate::Crc32;

use crate::recipe::ContentError;

const MAGIC: u32 = 0x55AA_1234;
const HEADER_SIZE: usize = 28;
/// The data follows the file list instead of being in a numbered archive.
const INLINE_ARCHIVE: u16 = 0x7FFF;

#[derive(Debug)]
struct Entry {
    crc: u32,
    preload: Vec<u8>,
    archive: u16,
    offset: u32,
    length: u32,
}

#[derive(Debug)]
pub(crate) struct Vpk {
    path: PathBuf,
    data_start: u64,
    entries: HashMap<String, Entry>,
}

/// Cuts pieces off the front of a file list.
struct Tree<'a>(&'a [u8]);

impl<'a> Tree<'a> {
    fn take(&mut self, len: usize) -> Option<&'a [u8]> {
        let (value, rest) = self.0.split_at_checked(len)?;
        self.0 = rest;
        Some(value)
    }

    fn u16(&mut self) -> Option<u16> {
        self.take(2)?.try_into().ok().map(u16::from_le_bytes)
    }

    fn u32(&mut self) -> Option<u32> {
        self.take(4)?.try_into().ok().map(u32::from_le_bytes)
    }

    /// Read text up to its zero byte.
    fn text(&mut self) -> Option<&'a str> {
        let len = self.0.iter().position(|byte| *byte == 0)?;
        std::str::from_utf8(self.take(len + 1)?.get(..len)?).ok()
    }

    /// Whether another group follows. An empty text ends each list of groups.
    fn more(&mut self) -> Option<bool> {
        let more = *self.0.first()? != 0;
        if !more {
            self.take(1)?;
        }
        Some(more)
    }

    fn entries(&mut self) -> Option<HashMap<String, Entry>> {
        let mut entries = HashMap::new();
        while self.more()? {
            let ext = self.text()?;
            while self.more()? {
                let folder = self.text()?;
                while self.more()? {
                    let stem = self.text()?;
                    let crc = self.u32()?;
                    let preload = usize::from(self.u16()?);
                    let (archive, offset, length) = (self.u16()?, self.u32()?, self.u32()?);
                    if self.u16()? != 0xFFFF {
                        return None;
                    }
                    let name = if folder == " " {
                        format!("{stem}.{ext}")
                    } else {
                        format!("{folder}/{stem}.{ext}")
                    };
                    let entry = Entry {
                        crc,
                        preload: self.take(preload)?.to_vec(),
                        archive,
                        offset,
                        length,
                    };
                    if entries.insert(name, entry).is_some() {
                        return None;
                    }
                }
            }
        }
        self.0.is_empty().then_some(entries)
    }
}

impl Vpk {
    pub(crate) fn open(path: &Path) -> Result<Self, ContentError> {
        let failed = |error| ContentError::new(format!("Cannot read {}: {error}", path.display()));
        let invalid = || ContentError::new(format!("{} is not a valid VPK", path.display()));
        let mut file = File::open(path).map_err(failed)?;
        let mut header = [0; HEADER_SIZE];
        file.read_exact(&mut header).map_err(failed)?;
        let mut fields = Tree(&header);
        if fields.u32() != Some(MAGIC) || fields.u32() != Some(2) {
            return Err(invalid());
        }
        let size = u64::from(fields.u32().ok_or_else(invalid)?);
        let mut tree = Vec::new();
        file.take(size).read_to_end(&mut tree).map_err(failed)?;
        Ok(Self {
            path: path.to_owned(),
            data_start: HEADER_SIZE as u64 + size,
            entries: Tree(&tree).entries().ok_or_else(invalid)?,
        })
    }

    pub(crate) fn names(&self) -> impl Iterator<Item = &String> {
        self.entries.keys()
    }

    pub(crate) fn read(&self, name: &str) -> Result<Vec<u8>, ContentError> {
        let entry = self
            .entries
            .get(name)
            .ok_or_else(|| ContentError::new(format!("The game files do not contain {name}")))?;
        let (path, start) = if entry.archive == INLINE_ARCHIVE {
            (self.path.clone(), self.data_start)
        } else {
            let own = self.path.file_name().unwrap_or_default().to_string_lossy();
            let archive = own.replace("_dir.vpk", &format!("_{:03}.vpk", entry.archive));
            (self.path.with_file_name(archive), 0)
        };
        let mut data = entry.preload.clone();
        File::open(&path)
            .and_then(|mut file| {
                file.seek(SeekFrom::Start(start + u64::from(entry.offset)))?;
                file.take(u64::from(entry.length)).read_to_end(&mut data)
            })
            .map_err(|error| {
                ContentError::new(format!("Cannot read {}: {error}", path.display()))
            })?;
        if crc32(&data) != entry.crc {
            return Err(ContentError::new(format!(
                "{name} is damaged. Verify the game files in Steam."
            )));
        }
        Ok(data)
    }
}

fn crc32(data: &[u8]) -> u32 {
    let mut crc = Crc32::new();
    crc.update(data);
    crc.checksum()
}

/// Write one file that contains everything, in a stable order.
pub(crate) fn build(files: &BTreeMap<String, Vec<u8>>) -> Result<Vec<u8>, ContentError> {
    let too_large = |_| ContentError::new("The server's files are too large");
    let mut groups: BTreeMap<&str, BTreeMap<&str, BTreeMap<&str, &[u8]>>> = BTreeMap::new();
    for (name, data) in files {
        let (folder, file) = name.rsplit_once('/').unwrap_or((" ", name));
        let (stem, ext) = file
            .rsplit_once('.')
            .ok_or_else(|| ContentError::new(format!("{name} needs a file extension")))?;
        let folders = groups.entry(ext).or_default();
        folders.entry(folder).or_default().insert(stem, data);
    }
    let mut tree = Vec::new();
    let mut body: Vec<u8> = Vec::new();
    let text = |tree: &mut Vec<u8>, text: &str| {
        tree.extend(text.as_bytes());
        tree.push(0);
    };
    for (ext, folders) in groups {
        text(&mut tree, ext);
        for (folder, stems) in folders {
            text(&mut tree, folder);
            for (stem, data) in stems {
                text(&mut tree, stem);
                tree.extend(crc32(data).to_le_bytes());
                tree.extend(0_u16.to_le_bytes());
                tree.extend(INLINE_ARCHIVE.to_le_bytes());
                tree.extend(u32::try_from(body.len()).map_err(too_large)?.to_le_bytes());
                tree.extend(u32::try_from(data.len()).map_err(too_large)?.to_le_bytes());
                tree.extend(0xFFFF_u16.to_le_bytes());
                body.extend(data);
            }
            tree.push(0);
        }
        tree.push(0);
    }
    tree.push(0);

    let mut output = Vec::with_capacity(HEADER_SIZE + tree.len() + body.len());
    output.extend(MAGIC.to_le_bytes());
    output.extend(2_u32.to_le_bytes());
    output.extend(u32::try_from(tree.len()).map_err(too_large)?.to_le_bytes());
    output.extend(u32::try_from(body.len()).map_err(too_large)?.to_le_bytes());
    output.resize(HEADER_SIZE, 0);
    output.extend(tree);
    output.extend(body);
    Ok(output)
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    #[test]
    fn files_round_trip_and_damage_is_found() {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("pak01_dir.vpk");
        let files = BTreeMap::from([
            ("readme.txt".to_owned(), b"root".to_vec()),
            ("scripts/a.vdata_c".to_owned(), b"first".to_vec()),
            ("scripts/deep/a.vdata_c".to_owned(), Vec::new()),
        ]);
        let mut packed = build(&files).unwrap();
        std::fs::write(&path, &packed).unwrap();
        let vpk = Vpk::open(&path).unwrap();
        assert_eq!(vpk.names().count(), files.len());
        for (name, data) in &files {
            assert_eq!(&vpk.read(name).unwrap(), data);
        }
        assert!(vpk.read("scripts/missing.vdata_c").is_err());

        *packed.last_mut().unwrap() ^= 1;
        std::fs::write(&path, &packed).unwrap();
        assert!(vpk.read("scripts/a.vdata_c").is_err());
        std::fs::write(&path, &packed[..40]).unwrap();
        assert!(Vpk::open(&path).is_err());
    }

    #[test]
    fn data_can_be_in_numbered_archives() {
        let temp = tempfile::tempdir().unwrap();
        let mut tree = b"txt\0 \0a\0".to_vec();
        tree.extend(crc32(b"onetwo").to_le_bytes());
        tree.extend([3, 0, 7, 0, 2, 0, 0, 0, 3, 0, 0, 0, 0xFF, 0xFF]);
        tree.extend(b"one\0\0\0");
        let mut file = [MAGIC, 2, u32::try_from(tree.len()).unwrap(), 0, 0, 0, 0]
            .map(u32::to_le_bytes)
            .concat();
        file.extend(tree);
        std::fs::write(temp.path().join("pak01_dir.vpk"), file).unwrap();
        std::fs::write(temp.path().join("pak01_007.vpk"), b"..two..").unwrap();
        let vpk = Vpk::open(&temp.path().join("pak01_dir.vpk")).unwrap();
        assert_eq!(vpk.read("a.txt").unwrap(), b"onetwo");
    }
}
