//! A server's changes to Valve's data files, applied to the player's own copy.
//!
//! The C# version is `server/content/Recipe.cs`. A recipe comes from a
//! stranger's server, so everything here is limited in size and checked against hashes.

use std::collections::BTreeMap;
use std::collections::btree_map::Entry;
use std::fmt;
use std::marker::PhantomData;

use serde::de::{self, Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};
use thiserror::Error;

use crate::kv3::{Document, MAX_DEPTH, Node, Value, kind};
use crate::maps::MapEntry;
use crate::modpack::sha256_bytes;
use crate::resource;

pub(crate) const MAX_RECIPE_SIZE: usize = 8 * 1024 * 1024;
const FORMAT: u32 = 1;
const MAX_FILES: usize = 4096;
const MAX_FILE_SIZE: usize = 64 * 1024 * 1024;
const MAX_FILES_SIZE: usize = 256 * 1024 * 1024;
const MAX_MAPS: usize = 8;
/// Copies can multiply: 30 of them could turn one value into a billion.
const MAX_COPIED_NODES: usize = 4_000_000;

const FILE_FOLDERS: &[&str] = &[
    "panorama",
    "materials",
    "models",
    "particles",
    "soundevents",
    "sounds",
];
/// Compiled assets only. Data files are left out, because they must go through operations.
const FILE_TYPES: &[&str] = &[
    "vjs_c",
    "vxml_c",
    "vcss_c",
    "vsvg_c",
    "vtex_c",
    "vmat_c",
    "vmdl_c",
    "vpcf_c",
    "vsnd_c",
    "vsndevts_c",
];

/// Why a recipe or game file cannot be used, in words for the player.
#[derive(Debug, Error)]
#[error("{0}")]
pub struct ContentError(String);

impl ContentError {
    pub(crate) fn new(message: impl Into<String>) -> Self {
        Self(message.into())
    }
}

type Result<T, E = ContentError> = std::result::Result<T, E>;

#[derive(Debug, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Recipe {
    #[serde(rename = "format")]
    _format: u32,
    pub(crate) game_build: u32,
    /// The Deadworks client files that `files` are added to.
    pub(crate) base: Option<Base>,
    /// Finished files by game path. The server offers each one under its hash.
    #[serde(deserialize_with = "unique")]
    pub(crate) files: BTreeMap<String, FileEntry>,
    /// Large maps that players download from their original page.
    #[serde(default, deserialize_with = "unique")]
    maps: BTreeMap<String, MapFile>,
    #[serde(deserialize_with = "unique")]
    data: BTreeMap<String, DataChange>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Base {
    pub(crate) version: u32,
    /// Hash of the unpacked VPK.
    #[serde(deserialize_with = "hex")]
    pub(crate) sha256: [u8; 32],
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FileEntry {
    #[serde(deserialize_with = "hex")]
    pub(crate) sha256: [u8; 32],
    pub(crate) size: usize,
}

#[derive(Debug, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct MapFile {
    version: String,
    url: String,
    #[serde(deserialize_with = "hex")]
    archive_sha256: [u8; 32],
    archive_size: u64,
    #[serde(deserialize_with = "hex")]
    sha256: [u8; 32],
    size: u64,
}

#[derive(Debug, serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct DataChange {
    #[serde(deserialize_with = "hex")]
    source_sha256: [u8; 32],
    #[serde(deserialize_with = "hex")]
    merged_sha256: [u8; 32],
    ops: Vec<Operation>,
}

/// One change to a data file. Paths are JSON Pointers (RFC 6901).
#[derive(Debug, serde::Deserialize)]
#[serde(tag = "op", rename_all = "lowercase", deny_unknown_fields)]
enum Operation {
    Set { path: String, value: Json },
    Copy { from: String, path: String },
    Remove { path: String },
}

/// A JSON value that keeps member order and rejects duplicate names.
#[derive(Debug)]
enum Json {
    Null,
    Bool(bool),
    Whole(i128),
    Real(f64),
    Text(String),
    Array(Vec<Self>),
    Object(Vec<(String, Self)>),
}

impl Json {
    fn whole(&self) -> Option<i128> {
        if let Self::Whole(number) = self {
            return Some(*number);
        }
        // The parser reads "-0" as a decimal number.
        matches!(self, Self::Real(number) if *number == 0.0 && number.is_sign_negative())
            .then_some(0)
    }

    #[allow(
        clippy::cast_precision_loss,
        reason = "the nearest decimal is what the C# side stores"
    )]
    const fn number(&self) -> Option<f64> {
        match self {
            Self::Whole(number) => Some(*number as f64),
            Self::Real(number) => Some(*number),
            Self::Null | Self::Bool(_) | Self::Text(_) | Self::Array(_) | Self::Object(_) => None,
        }
    }
}

impl<'de> Deserialize<'de> for Json {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct JsonVisitor;
        impl<'de> Visitor<'de> for JsonVisitor {
            type Value = Json;

            fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                f.write_str("a JSON value")
            }
            fn visit_unit<E>(self) -> Result<Json, E> {
                Ok(Json::Null)
            }
            fn visit_bool<E>(self, value: bool) -> Result<Json, E> {
                Ok(Json::Bool(value))
            }
            fn visit_i64<E>(self, value: i64) -> Result<Json, E> {
                Ok(Json::Whole(value.into()))
            }
            fn visit_u64<E>(self, value: u64) -> Result<Json, E> {
                Ok(Json::Whole(value.into()))
            }
            fn visit_f64<E>(self, value: f64) -> Result<Json, E> {
                Ok(Json::Real(value))
            }
            fn visit_str<E>(self, value: &str) -> Result<Json, E> {
                Ok(Json::Text(value.to_owned()))
            }
            fn visit_seq<A: SeqAccess<'de>>(self, mut items: A) -> Result<Json, A::Error> {
                let mut array = Vec::new();
                while let Some(item) = items.next_element()? {
                    array.push(item);
                }
                Ok(Json::Array(array))
            }
            fn visit_map<A: MapAccess<'de>>(self, mut members: A) -> Result<Json, A::Error> {
                let mut object: Vec<(String, Json)> = Vec::new();
                while let Some((name, value)) = members.next_entry()? {
                    if object.iter().any(|(other, _)| *other == name) {
                        return Err(de::Error::custom(format!("duplicate name {name}")));
                    }
                    object.push((name, value));
                }
                Ok(Json::Object(object))
            }
        }
        deserializer.deserialize_any(JsonVisitor)
    }
}

/// Read an object, and reject duplicate names instead of using the last one.
fn unique<'de, D, T>(deserializer: D) -> Result<BTreeMap<String, T>, D::Error>
where
    D: Deserializer<'de>,
    T: Deserialize<'de>,
{
    struct Unique<T>(PhantomData<T>);
    impl<'de, T: Deserialize<'de>> Visitor<'de> for Unique<T> {
        type Value = BTreeMap<String, T>;

        fn expecting(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
            f.write_str("an object")
        }
        fn visit_map<A: MapAccess<'de>>(self, mut members: A) -> Result<Self::Value, A::Error> {
            let mut map = BTreeMap::new();
            while let Some((name, value)) = members.next_entry()? {
                match map.entry(name) {
                    Entry::Vacant(entry) => entry.insert(value),
                    Entry::Occupied(entry) => {
                        let error = format!("duplicate name {}", entry.key());
                        return Err(de::Error::custom(error));
                    }
                };
            }
            Ok(map)
        }
    }
    deserializer.deserialize_map(Unique(PhantomData))
}

/// Read a SHA-256 as 64 lowercase hexadecimal digits.
pub(crate) fn hex<'de, D: Deserializer<'de>>(deserializer: D) -> Result<[u8; 32], D::Error> {
    let text = String::deserialize(deserializer)?;
    parse_hex(&text).ok_or_else(|| de::Error::custom("invalid SHA-256"))
}

fn parse_hex(text: &str) -> Option<[u8; 32]> {
    let digit = |byte: u8| match byte {
        b'0'..=b'9' => Some(byte - b'0'),
        b'a'..=b'f' => Some(byte - b'a' + 10),
        _ => None,
    };
    if text.len() != 64 {
        return None;
    }
    let mut hash = [0; 32];
    for (byte, [high, low]) in hash.iter_mut().zip(text.as_bytes().as_chunks::<2>().0) {
        *byte = digit(*high)? << 4 | digit(*low)?;
    }
    Some(hash)
}

/// The type of a file whose path has only safe names, together with its top folder.
fn split_path(path: &str) -> Option<(&str, &str)> {
    let (folders, file) = path.rsplit_once('/')?;
    let (stem, kind) = file.split_once('.')?;
    let safe = |name: &str| {
        let allowed = |b: u8| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'_';
        !name.is_empty() && name.bytes().all(allowed)
    };
    let valid = safe(stem) && folders.split('/').all(safe);
    valid.then(|| (folders.split('/').next().unwrap_or(folders), kind))
}

fn is_allowed_file(path: &str) -> bool {
    split_path(path)
        .is_some_and(|(folder, kind)| FILE_FOLDERS.contains(&folder) && FILE_TYPES.contains(&kind))
}

impl Recipe {
    pub(crate) fn parse(json: &[u8]) -> Result<Self> {
        #[derive(serde::Deserialize)]
        struct Head {
            format: u32,
        }
        let invalid = |error| ContentError::new(format!("The server's recipe is invalid: {error}"));
        let head: Head = serde_json::from_slice(json).map_err(invalid)?;
        if head.format != FORMAT {
            return Err(ContentError::new(
                "This server needs a newer Glutenic Launcher.",
            ));
        }
        let recipe: Self = serde_json::from_slice(json).map_err(invalid)?;
        recipe.check()?;
        Ok(recipe)
    }

    fn check(&self) -> Result<()> {
        for path in self.data.keys() {
            if split_path(path) != Some(("scripts", "vdata_c")) {
                return Err(ContentError::new(format!("Servers may not change {path}")));
            }
        }
        if let Some(path) = self.files.keys().find(|path| !is_allowed_file(path)) {
            return Err(ContentError::new(format!("Servers may not send {path}")));
        }
        let sizes = || self.files.values().map(|file| file.size);
        if self.files.len() > MAX_FILES
            || self.maps.len() > MAX_MAPS
            || sizes().any(|size| size > MAX_FILE_SIZE)
            || sizes().sum::<usize>() > MAX_FILES_SIZE
        {
            return Err(ContentError::new("The server's files are too large"));
        }
        Ok(())
    }

    pub(crate) fn maps(&self) -> Result<Vec<MapEntry>> {
        let entries = self.maps.iter().map(|(id, map)| {
            let entry = MapEntry {
                id: id.clone(),
                version: map.version.clone(),
                size_bytes: map.size,
                sha256: map.sha256,
                archive_size_bytes: map.archive_size,
                archive_sha256: map.archive_sha256,
                download_url: map.url.clone(),
            };
            let valid = entry.is_valid() && is_original_page(&map.url);
            valid
                .then_some(entry)
                .ok_or_else(|| ContentError::new(format!("The server's map {id} is invalid")))
        });
        entries.collect()
    }

    /// Return the merged data files. Fails unless every hash matches.
    pub(crate) fn apply(
        &self,
        mut read: impl FnMut(&str) -> Result<Vec<u8>>,
    ) -> Result<BTreeMap<String, Vec<u8>>> {
        let mut files = BTreeMap::new();
        for (name, change) in &self.data {
            let in_file = |error| ContentError::new(format!("{name}: {error}"));
            let source = read(name)?;
            if sha256_bytes(&source) != change.source_sha256 {
                return Err(ContentError::new(format!(
                    "Your {name} differs from the server's. Update Deadlock or verify its files in Steam."
                )));
            }
            let mut document = Document::parse(resource::data(&source)?).map_err(in_file)?;
            let mut copied = 0;
            for operation in &change.ops {
                operation
                    .apply(&mut document.root, &mut copied)
                    .map_err(in_file)?;
            }
            let (data, hash) = document.write()?;
            if hash != change.merged_sha256 {
                return Err(ContentError::new(format!(
                    "{name} did not merge to the expected result"
                )));
            }
            files.insert(name.clone(), resource::replace_data(&source, &data)?);
        }
        Ok(files)
    }
}

/// Servers may only point to `GameBanana`, so they cannot make the launcher read other addresses.
fn is_original_page(url: &str) -> bool {
    url.strip_prefix("https://gamebanana.com/dl/")
        .is_some_and(|id| !id.is_empty() && id.bytes().all(|byte| byte.is_ascii_digit()))
}

fn missing(path: &str) -> ContentError {
    ContentError::new(format!("{path} does not exist"))
}

/// The child of an object or array, or `None` if it does not exist.
fn child<'a>(node: &'a mut Node, name: &str) -> Option<&'a mut Node> {
    match &mut node.value {
        Value::Object(members) => {
            let found = members.iter_mut().find(|(other, _)| other == name);
            found.map(|(_, child)| child)
        }
        Value::Array { items, .. } => items.get_mut(index(name)?),
        Value::Constant | Value::Bits(_) | Value::Text(_) => None,
    }
}

fn index(name: &str) -> Option<usize> {
    let canonical = name == "0" || !name.starts_with('0');
    (canonical && name.bytes().all(|byte| byte.is_ascii_digit()))
        .then(|| name.parse().ok())
        .flatten()
}

fn names(path: &str) -> Result<impl Iterator<Item = String>> {
    let path = path
        .strip_prefix('/')
        .ok_or_else(|| ContentError::new(format!("Invalid path '{path}'")))?;
    let parts = path.split('/');
    // Paths and new values may each use half of the depth that a file can have.
    if parts.clone().count() > MAX_DEPTH / 2 {
        return Err(ContentError::new("A path is too deep"));
    }
    Ok(parts.map(|part| part.replace("~1", "/").replace("~0", "~")))
}

/// The container that a path points into, and the last part of the path.
fn split<'a>(root: &'a mut Node, path: &str) -> Result<(&'a mut Node, String)> {
    let mut names = names(path)?.peekable();
    let mut node = root;
    while let Some(name) = names.next() {
        if names.peek().is_none() {
            return Ok((node, name));
        }
        node = child(node, &name).ok_or_else(|| missing(path))?;
    }
    Err(missing(path))
}

/// Number of values in this one, and how deep they go.
fn measure(node: &Node) -> (usize, usize) {
    let add = |(count, depth): (usize, usize), child: &Node| {
        let (more, deeper) = measure(child);
        (count + more, depth.max(deeper + 1))
    };
    match &node.value {
        Value::Object(members) => members.iter().map(|(_, child)| child).fold((1, 0), add),
        Value::Array { items, .. } => items.iter().fold((1, 0), add),
        Value::Constant | Value::Bits(_) | Value::Text(_) => (1, 0),
    }
}

impl Operation {
    fn apply(&self, root: &mut Node, copied: &mut usize) -> Result<()> {
        match self {
            Self::Set { path, value } => set(root, path, value),
            Self::Copy { from, path } => {
                let (parent, name) = split(root, from)?;
                let source = child(parent, &name).ok_or_else(|| missing(from))?;
                let (count, depth) = measure(source);
                *copied += count;
                if *copied > MAX_COPIED_NODES || depth > MAX_DEPTH / 2 {
                    return Err(ContentError::new("The recipe copies too much"));
                }
                let copy = source.clone();
                let (target, name) = split(root, path)?;
                if let Value::Object(members) = &mut target.value
                    && members.iter().all(|(other, _)| *other != name)
                {
                    members.push((name, copy));
                    return Ok(());
                }
                Err(ContentError::new(format!(
                    "{path} already exists or cannot be added"
                )))
            }
            Self::Remove { path } => {
                let (parent, name) = split(root, path)?;
                let found = match &mut parent.value {
                    Value::Object(members) => {
                        let index = members.iter().position(|(other, _)| *other == name);
                        index.map(|index| drop(members.remove(index)))
                    }
                    Value::Array { items, .. } => index(&name)
                        .filter(|index| *index < items.len())
                        .map(|index| drop(items.remove(index))),
                    Value::Constant | Value::Bits(_) | Value::Text(_) => None,
                };
                found.ok_or_else(|| missing(path))
            }
        }
    }
}

/// Change a value, or add one to an object. A changed value keeps its type.
fn set(root: &mut Node, path: &str, value: &Json) -> Result<()> {
    let (parent, name) = split(root, path)?;
    let typed = matches!(
        parent.value,
        Value::Array {
            shared: Some(_),
            ..
        }
    );
    if let Some(node) = child(parent, &name) {
        let (kind, value) = convert(node.kind, value)
            .filter(|(kind, _)| !typed || *kind == node.kind)
            .ok_or_else(|| ContentError::new(format!("{path} cannot hold the new value")))?;
        node.kind = kind;
        node.value = value;
        return Ok(());
    }
    let Value::Object(members) = &mut parent.value else {
        return Err(missing(path));
    };
    let node = create(value)
        .ok_or_else(|| ContentError::new(format!("The new value of {path} is out of range")))?;
    members.push((name, node));
    Ok(())
}

/// The new type and value, or `None` if the old type cannot hold it.
fn convert(old: u8, value: &Json) -> Option<(u8, Value)> {
    let bits = |bits: u64| Some((old, Value::Bits(bits)));
    let whole = || value.whole();
    match old {
        kind::NULL if !matches!(value, Json::Object(_) | Json::Array(_)) => {
            create(value).map(|node| (node.kind, node.value))
        }
        kind::STRING => {
            let Json::Text(text) = value else { return None };
            Some((old, Value::Text(text.clone())))
        }
        kind::TRUE | kind::FALSE | kind::BOOL => {
            let Json::Bool(value) = value else {
                return None;
            };
            if old == kind::BOOL {
                bits(u64::from(*value))
            } else {
                Some((boolean(*value), Value::Constant))
            }
        }
        // A stored double keeps its bytes. Only constants change type, and only if they must.
        kind::DOUBLE => value.number().and_then(|number| bits(number.to_bits())),
        kind::DOUBLE_ZERO | kind::DOUBLE_ONE => value.number().map(compact_real),
        kind::FLOAT => {
            #[allow(clippy::cast_possible_truncation, reason = "checked below")]
            let number = value.number()? as f32;
            number.is_finite().then(|| bits(number.to_bits().into()))?
        }
        kind::INT64_ZERO | kind::INT64_ONE => compact_whole(whole()?),
        kind::INT64 => bits(i64::try_from(whole()?).ok()?.cast_unsigned()),
        kind::UINT64 => bits(u64::try_from(whole()?).ok()?),
        kind::INT32 => bits(i32::try_from(whole()?).ok()?.cast_unsigned().into()),
        kind::UINT32 => bits(u32::try_from(whole()?).ok()?.into()),
        kind::INT16 => bits(i16::try_from(whole()?).ok()?.cast_unsigned().into()),
        kind::UINT16 => bits(u16::try_from(whole()?).ok()?.into()),
        kind::INT8 => bits(i8::try_from(whole()?).ok()?.cast_unsigned().into()),
        kind::UINT8 => bits(u8::try_from(whole()?).ok()?.into()),
        _ => None,
    }
}

const fn boolean(value: bool) -> u8 {
    if value { kind::TRUE } else { kind::FALSE }
}

fn compact_whole(number: i128) -> Option<(u8, Value)> {
    Some(match number {
        0 => (kind::INT64_ZERO, Value::Constant),
        1 => (kind::INT64_ONE, Value::Constant),
        _ => {
            let number = i64::try_from(number).ok()?;
            (kind::INT64, Value::Bits(number.cast_unsigned()))
        }
    })
}

#[allow(clippy::float_cmp, reason = "only the exact numbers have constants")]
fn compact_real(number: f64) -> (u8, Value) {
    if number == 0.0 {
        (kind::DOUBLE_ZERO, Value::Constant)
    } else if number == 1.0 {
        (kind::DOUBLE_ONE, Value::Constant)
    } else {
        (kind::DOUBLE, Value::Bits(number.to_bits()))
    }
}

fn create(value: &Json) -> Option<Node> {
    let (kind, value) = match value {
        Json::Null => (kind::NULL, Value::Constant),
        Json::Bool(value) => (boolean(*value), Value::Constant),
        Json::Text(text) => (kind::STRING, Value::Text(text.clone())),
        Json::Whole(_) | Json::Real(_) => match value.whole() {
            Some(number) => compact_whole(number)?,
            None => compact_real(value.number()?),
        },
        Json::Object(members) => {
            let members = members
                .iter()
                .map(|(name, value)| Some((name.clone(), create(value)?)));
            (kind::OBJECT, Value::Object(members.collect::<Option<_>>()?))
        }
        Json::Array(items) => {
            let items = items.iter().map(create).collect::<Option<_>>()?;
            let shared = None;
            (kind::ARRAY, Value::Array { items, shared })
        }
    };
    Some(Node {
        kind,
        flag: 0,
        value,
    })
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    const RECIPE: &str = include_str!("../../shared/fixtures/recipe/recipe.json");
    const SOURCE: &[u8] = include_bytes!("../../shared/fixtures/recipe/source.vdata_c");
    const ABILITIES: &str = "scripts/abilities.vdata_c";

    fn apply(json: &str) -> Result<Vec<u8>> {
        let mut files = Recipe::parse(json.as_bytes())?.apply(|name| {
            assert_eq!(name, ABILITIES);
            Ok(SOURCE.to_vec())
        })?;
        Ok(files.remove(ABILITIES).unwrap())
    }

    #[test]
    fn the_shared_recipe_reaches_the_same_result_as_the_server() {
        let merged = apply(RECIPE).unwrap();
        let mut root = Document::parse(resource::data(&merged).unwrap())
            .unwrap()
            .root;
        let mut text = |path| {
            let (parent, name) = split(&mut root, path).unwrap();
            child(parent, &name).unwrap().value.clone()
        };
        let health = "/upgrade_new/m_mapAbilityProperties/BonusHealth/m_strValue";
        assert_eq!(text(health), Value::Text("500".to_owned()));
        assert_eq!(text("/a~1b~0c"), Value::Bits(2.5_f64.to_bits()));
    }

    #[test]
    fn changed_recipes_are_refused() {
        let fails = |from: &str, to: &str, expected: &str| {
            assert!(RECIPE.contains(from), "{from}");
            let error = apply(&RECIPE.replacen(from, to, 1))
                .unwrap_err()
                .to_string();
            assert!(error.contains(expected), "{error}");
        };
        fails(
            "\"format\": 1",
            "\"format\": 2, \"new\": 1",
            "newer Glutenic Launcher",
        );
        fails("\"format\": 1", "\"format\": 1, \"new\": 1", "invalid");
        fails("\"files\": {}", "\"files\": {}, \"files\": {}", "invalid");
        fails("\"op\": \"copy\"", "\"op\": \"run\"", "invalid");
        fails("\"value\": 2.5", "\"value\": 2.5, \"more\": 1", "invalid");
        fails(
            "\"value\": \"500\"",
            "\"value\": \"501\"",
            "expected result",
        );
        fails("\"value\": \"500\"", "\"value\": 500", "cannot hold");
        fails(
            "\"source_sha256\": \"3",
            "\"source_sha256\": \"4",
            "differs",
        );
        fails(
            "\"path\": \"/upgrade_new\"",
            "\"path\": \"/upgrade_old\"",
            "already exists",
        );
        fails(
            "/upgrade_new/unused/0",
            "/upgrade_new/unused/00",
            "does not exist",
        );
        fails(
            "/upgrade_new/unused/0",
            "/upgrade_new/unused/99",
            "does not exist",
        );
        fails(
            "scripts/abilities.vdata_c",
            "cfg/autoexec.cfg",
            "may not change",
        );
        fails(
            "scripts/abilities.vdata_c",
            "scripts/../abilities.vdata_c",
            "may not change",
        );
    }

    #[test]
    fn only_compiled_assets_with_plain_names_are_allowed() {
        for path in ["panorama/scripts/dw_bootstrap.vjs_c", "sounds/a/b_2.vsnd_c"] {
            assert!(is_allowed_file(path), "{path}");
        }
        for path in [
            "panorama/a.vjs",
            "panorama/a.vdata_c",
            "scripts/abilities.vdata_c",
            "cfg/autoexec.cfg",
            "panorama/../cfg/a.vjs_c",
            "panorama//a.vjs_c",
            "/panorama/a.vjs_c",
            "panorama/A.vjs_c",
            "panorama/a.exe.vjs_c",
            "panorama/a.vjs_c\n",
            "panorama\\a.vjs_c",
            "a.vjs_c",
        ] {
            assert!(!is_allowed_file(path), "{path}");
        }
    }

    #[test]
    fn copies_cannot_fill_the_memory() {
        let doubling: Vec<_> = (0..60)
            .map(|index| format!(r#"{{"op":"copy","from":"/m","path":"/m/x{index}"}}"#))
            .collect();
        let ops = format!(
            r#"[{{"op":"set","path":"/m","value":{{"a":1}}}},{}]"#,
            doubling.join(",")
        );
        let ops: Vec<Operation> = serde_json::from_str(&ops).unwrap();
        let mut document = Document::parse(resource::data(SOURCE).unwrap()).unwrap();
        let mut copied = 0;
        let result = ops
            .iter()
            .try_for_each(|op| op.apply(&mut document.root, &mut copied));
        assert!(result.unwrap_err().to_string().contains("too much"));
    }

    #[test]
    fn numbers_keep_their_type_and_range() {
        let convert = |old, json: &str| convert(old, &serde_json::from_str(json).unwrap());
        let bits = |kind, bits| Some((kind, Value::Bits(bits)));
        let constant = |kind| Some((kind, Value::Constant));
        assert_eq!(convert(kind::INT8, "-1"), bits(kind::INT8, 0xFF));
        assert_eq!(convert(kind::INT8, "128"), None);
        assert_eq!(convert(kind::INT32, "1.0"), None);
        assert_eq!(
            convert(kind::UINT64, "18446744073709551615"),
            bits(kind::UINT64, u64::MAX)
        );
        assert_eq!(convert(kind::INT64_ONE, "0"), constant(kind::INT64_ZERO));
        assert_eq!(convert(kind::INT64_ONE, "7"), bits(kind::INT64, 7));
        assert_eq!(
            convert(kind::DOUBLE, "1"),
            bits(kind::DOUBLE, 1_f64.to_bits())
        );
        assert_eq!(convert(kind::DOUBLE_ZERO, "1"), constant(kind::DOUBLE_ONE));
        assert_eq!(
            convert(kind::DOUBLE, "-0"),
            bits(kind::DOUBLE, (-0_f64).to_bits())
        );
        assert_eq!(convert(kind::NULL, "-0"), constant(kind::INT64_ZERO));
        assert_eq!(convert(kind::NULL, "0.0"), constant(kind::DOUBLE_ZERO));
        assert_eq!(convert(kind::NULL, "[]"), None);
        assert_eq!(
            convert(kind::FLOAT, "0.1"),
            bits(kind::FLOAT, 0.1_f32.to_bits().into())
        );
        assert_eq!(convert(kind::FLOAT, "1e300"), None);
        assert_eq!(convert(kind::TRUE, "false"), constant(kind::FALSE));
        assert_eq!(convert(kind::OBJECT, "1"), None);
    }

    #[test]
    fn maps_come_only_from_their_original_page() {
        let map = |url: &str| {
            let hash = "0".repeat(64);
            let json = format!(
                r#"{{"format":1,"game_build":1,"files":{{}},"data":{{}},"maps":{{"dl_test":{{
                "version":"1","url":"{url}","archive_sha256":"{hash}","archive_size":9,
                "sha256":"{hash}","size":9}}}}}}"#
            );
            Recipe::parse(json.as_bytes()).unwrap().maps()
        };
        assert_eq!(map("https://gamebanana.com/dl/123").unwrap().len(), 1);
        for url in [
            "http://gamebanana.com/dl/123",
            "https://gamebanana.com.example/dl/123",
            "https://gamebanana.com/dl/123?x",
            "https://192.0.2.1/dl/123",
        ] {
            assert!(map(url).is_err(), "{url}");
        }
    }
}
