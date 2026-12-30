//! Swaps the data inside a compiled Source 2 file such as `abilities.vdata_c`.
//! The C# version is `server/content/ResourceFile.cs`.

use crate::recipe::ContentError;

const DATA: [u8; 4] = *b"DATA";
/// Describes the old data, so it goes when the data changes.
const EDIT_INFO: [u8; 4] = *b"FLCI";

type Block<'a> = ([u8; 4], &'a [u8]);

fn array(file: &[u8], offset: usize) -> Option<[u8; 4]> {
    file.get(offset..)?.first_chunk().copied()
}

fn size(file: &[u8], offset: usize) -> Option<usize> {
    array(file, offset).and_then(|bytes| u32::from_le_bytes(bytes).try_into().ok())
}

fn blocks(file: &[u8]) -> Result<Vec<Block<'_>>, ContentError> {
    let read = || {
        let start = 8 + size(file, 8)?;
        let mut blocks = Vec::new();
        for index in 0..size(file, 12)? {
            let entry = start + 12 * index;
            let offset = entry + 4 + size(file, entry + 4)?;
            let data = file.get(offset..offset + size(file, entry + 8)?)?;
            blocks.push((array(file, entry)?, data));
        }
        Some(blocks)
    };
    read().ok_or_else(|| ContentError::new("Not a compiled Source 2 file"))
}

pub(crate) fn data(file: &[u8]) -> Result<&[u8], ContentError> {
    let found = blocks(file)?.into_iter().find(|(kind, _)| *kind == DATA);
    found
        .map(|(_, data)| data)
        .ok_or_else(|| ContentError::new("Compiled file has no DATA block"))
}

pub(crate) fn replace_data(file: &[u8], data: &[u8]) -> Result<Vec<u8>, ContentError> {
    let too_large = |_| ContentError::new("Merged data is too large");
    let mut blocks = blocks(file)?;
    blocks.retain(|(kind, _)| *kind != EDIT_INFO);
    let start = 16 + 12 * blocks.len();
    let mut output = vec![0; start];
    for (index, (kind, bytes)) in blocks.iter().enumerate() {
        let bytes = if *kind == DATA { data } else { bytes };
        output.resize(output.len().next_multiple_of(16), 0);
        let entry = 16 + 12 * index;
        let offset = u32::try_from(output.len() - entry - 4).map_err(too_large)?;
        let length = u32::try_from(bytes.len()).map_err(too_large)?;
        output[entry..entry + 4].copy_from_slice(kind);
        output[entry + 4..entry + 8].copy_from_slice(&offset.to_le_bytes());
        output[entry + 8..entry + 12].copy_from_slice(&length.to_le_bytes());
        output.extend(bytes);
    }
    let total = u32::try_from(output.len()).map_err(too_large)?;
    let count = u32::try_from(blocks.len()).map_err(too_large)?;
    output[..4].copy_from_slice(&total.to_le_bytes());
    output[4..8].copy_from_slice(&file[4..8]);
    output[8..12].copy_from_slice(&8_u32.to_le_bytes());
    output[12..16].copy_from_slice(&count.to_le_bytes());
    Ok(output)
}
