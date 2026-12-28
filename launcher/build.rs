//! Puts `icons/icon.ico` into the Windows executable. Linkers read compiled resources (`.res`), so
//! this writes one and needs no resource compiler.
#![allow(clippy::print_stdout, reason = "build scripts talk to Cargo on stdout")]

use std::path::PathBuf;
use std::{env, fs, io};

const RT_ICON: u16 = 3;
const RT_GROUP_ICON: u16 = 14;
/// `ICON_RESOURCE` in `src/app.rs`.
const GROUP_ID: u16 = 1;

fn main() -> io::Result<()> {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=icons/icon.ico");
    let is = |key: &str, value: &str| env::var(key).is_ok_and(|v| v == value);
    if !(is("CARGO_CFG_TARGET_OS", "windows") && is("CARGO_CFG_TARGET_ENV", "msvc")) {
        return Ok(());
    }
    let res = compile(&fs::read("icons/icon.ico")?)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "icons/icon.ico is damaged"))?;
    let out = env::var_os("OUT_DIR").ok_or(io::ErrorKind::NotFound)?;
    let path = PathBuf::from(out).join("icon.res");
    fs::write(&path, res)?;
    println!("cargo:rustc-link-arg-bins={}", path.display());
    Ok(())
}

/// Each image becomes an `RT_ICON`, and the `.ico` directory a group that names them by ID.
fn compile(ico: &[u8]) -> Option<Vec<u8>> {
    let count = u16::from_le_bytes(ico.get(4..6)?.try_into().ok()?);
    let mut group = ico.get(..6)?.to_vec();
    // A .res file starts with an empty resource.
    let mut res = Vec::new();
    resource(&mut res, 0, 0, &[])?;
    for (entry, id) in ico.get(6..)?.as_chunks::<16>().0.iter().zip(1..=count) {
        let number = |at: usize| -> Option<usize> {
            let bytes = entry.get(at..at + 4)?.try_into().ok()?;
            usize::try_from(u32::from_le_bytes(bytes)).ok()
        };
        let (size, offset) = (number(8)?, number(12)?);
        let image = ico.get(offset..offset.checked_add(size)?)?;
        resource(&mut res, RT_ICON, id, image)?;
        group.extend_from_slice(entry.get(..12)?);
        group.extend_from_slice(&id.to_le_bytes());
    }
    resource(&mut res, RT_GROUP_ICON, GROUP_ID, &group)?;
    Some(res)
}

fn resource(res: &mut Vec<u8>, kind: u16, id: u16, data: &[u8]) -> Option<()> {
    const HEADER: u32 = 32;
    res.extend_from_slice(&u32::try_from(data.len()).ok()?.to_le_bytes());
    res.extend_from_slice(&HEADER.to_le_bytes());
    for ordinal in [kind, id] {
        res.extend_from_slice(&[0xff, 0xff]);
        res.extend_from_slice(&ordinal.to_le_bytes());
    }
    // Data version, memory flags, language, version and characteristics.
    res.extend_from_slice(&[0; 16]);
    res.extend_from_slice(data);
    res.resize(res.len().next_multiple_of(4), 0);
    Some(())
}
