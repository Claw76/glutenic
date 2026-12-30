//! Binary KV3 v5, the format inside `*.vdata_c`. The C# version is `server/content/Kv3.cs`; both must
//! write the same uncompressed bytes, because recipes contain their hash.

use std::collections::HashMap;
use std::io::Read;

use sha2::{Digest, Sha256};

use crate::recipe::ContentError;

const MAGIC: u32 = 0x4B56_3305;
const HEADER_SIZE: usize = 120;
const TRAILER: [u8; 4] = 0xFFEE_DD00_u32.to_le_bytes();
const MAX_SIZE: usize = 256 << 20;
pub(crate) const MAX_DEPTH: usize = 256;

/// Wire types. Constants such as `TRUE` store no value.
pub mod kind {
    pub const NULL: u8 = 1;
    pub const BOOL: u8 = 2;
    pub const INT64: u8 = 3;
    pub const UINT64: u8 = 4;
    pub const DOUBLE: u8 = 5;
    pub const STRING: u8 = 6;
    pub const ARRAY: u8 = 8;
    pub const OBJECT: u8 = 9;
    /// Items share one type. The three kinds differ only in how they are stored.
    pub const TYPED_ARRAY: u8 = 10;
    pub const INT32: u8 = 11;
    pub const UINT32: u8 = 12;
    pub const TRUE: u8 = 13;
    pub const FALSE: u8 = 14;
    pub const INT64_ZERO: u8 = 15;
    pub const INT64_ONE: u8 = 16;
    pub const DOUBLE_ZERO: u8 = 17;
    pub const DOUBLE_ONE: u8 = 18;
    pub const FLOAT: u8 = 19;
    pub const INT16: u8 = 20;
    pub const UINT16: u8 = 21;
    pub const INT8: u8 = 22;
    pub const UINT8: u8 = 23;
    pub const TYPED_ARRAY_SHORT: u8 = 24;
    pub const TYPED_ARRAY_AUX: u8 = 25;
}

/// A value in Valve's data. It keeps its wire type, so a file round-trips without loss.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Node {
    pub(crate) kind: u8,
    /// Marks strings that name a resource, sound and so on.
    pub(crate) flag: u8,
    pub(crate) value: Value,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Value {
    /// The type says it all, as for `TRUE`.
    Constant,
    /// The little-endian bytes of a number or boolean. The type gives the width.
    Bits(u64),
    Text(String),
    Object(Vec<(String, Node)>),
    Array {
        items: Vec<Node>,
        /// Type and flag of all items of a typed array.
        shared: Option<(u8, u8)>,
    },
}

/// Position of a type's lane, or `None` if it stores nothing there. Widths are 1, 2, 4 and 8.
const fn lane_of(kind: u8) -> Option<usize> {
    match kind {
        kind::BOOL | kind::INT8 | kind::UINT8 => Some(0),
        kind::INT16 | kind::UINT16 => Some(1),
        kind::INT32 | kind::UINT32 | kind::FLOAT => Some(2),
        kind::INT64 | kind::UINT64 | kind::DOUBLE => Some(3),
        _ => None,
    }
}

fn damaged() -> ContentError {
    ContentError::new("Damaged KV3 data")
}

fn unsupported() -> ContentError {
    ContentError::new("Unsupported KV3 data")
}

fn u32_at(data: &[u8], offset: usize) -> Result<u32, ContentError> {
    let bytes = data.get(offset..).and_then(<[u8]>::first_chunk);
    bytes
        .map(|bytes| u32::from_le_bytes(*bytes))
        .ok_or_else(damaged)
}

fn size_at(data: &[u8], offset: usize) -> Result<usize, ContentError> {
    let size = usize::try_from(u32_at(data, offset)?).map_err(|_| damaged())?;
    if size > MAX_SIZE {
        return Err(ContentError::new("KV3 data is too large"));
    }
    Ok(size)
}

/// Values are stored by width, each width in its own aligned lane.
struct Lanes<'a> {
    data: &'a [u8],
    next: [usize; 4],
    end: [usize; 4],
}

impl<'a> Lanes<'a> {
    fn new(data: &'a [u8], mut offset: usize, counts: [usize; 4]) -> Result<Self, ContentError> {
        let (mut next, mut end) = ([0; 4], [0; 4]);
        for (lane, count) in counts.into_iter().enumerate() {
            let width = 1 << lane;
            if count > 0 {
                offset = offset.next_multiple_of(width);
            }
            next[lane] = offset;
            offset += width * count;
            end[lane] = offset;
        }
        if offset > data.len() {
            return Err(damaged());
        }
        Ok(Self { data, next, end })
    }

    fn done(&self) -> bool {
        self.next == self.end
    }

    fn take(&mut self, lane: usize) -> Result<u64, ContentError> {
        let start = self.next[lane];
        let end = start + (1 << lane);
        if end > self.end[lane] {
            return Err(damaged());
        }
        self.next[lane] = end;
        let mut value = [0; 8];
        value[..end - start].copy_from_slice(&self.data[start..end]);
        Ok(u64::from_le_bytes(value))
    }

    /// A signed count or index. Negative ones mean "none".
    fn index(&mut self) -> Result<Option<usize>, ContentError> {
        let value = self.take(2)?;
        Ok(i32::try_from(value)
            .ok()
            .and_then(|value| value.try_into().ok()))
    }

    fn text(&mut self) -> Result<String, ContentError> {
        let rest = &self.data[self.next[0]..self.end[0]];
        let len = rest
            .iter()
            .position(|byte| *byte == 0)
            .ok_or_else(damaged)?;
        self.next[0] += len + 1;
        String::from_utf8(rest[..len].to_vec()).map_err(|_| damaged())
    }
}

fn unpack(method: u32, data: &[u8], size: usize) -> Result<Vec<u8>, ContentError> {
    let output = match method {
        0 => data.to_vec(),
        1 => unpack_lz4(data, size).ok_or_else(damaged)?,
        2 => {
            let decoder = ruzstd::decoding::StreamingDecoder::new(data).map_err(|_| damaged())?;
            let mut output = Vec::with_capacity(size);
            let limited = decoder.take(size as u64 + 1).read_to_end(&mut output);
            limited.map_err(|_| damaged())?;
            output
        }
        _ => return Err(unsupported()),
    };
    if output.len() != size {
        return Err(damaged());
    }
    Ok(output)
}

fn unpack_lz4(mut data: &[u8], size: usize) -> Option<Vec<u8>> {
    fn byte(data: &mut &[u8]) -> Option<u8> {
        let (first, rest) = data.split_first()?;
        *data = rest;
        Some(*first)
    }
    fn length(data: &mut &[u8], nibble: u8) -> Option<usize> {
        let mut length = usize::from(nibble);
        if nibble == 15 {
            loop {
                let more = byte(data)?;
                length += usize::from(more);
                if more != 255 {
                    break;
                }
            }
        }
        Some(length)
    }
    let mut output = Vec::with_capacity(size);
    while !data.is_empty() {
        let token = byte(&mut data)?;
        let literals = length(&mut data, token >> 4)?;
        let (literals, rest) = data.split_at_checked(literals)?;
        output.extend(literals);
        data = rest;
        if data.is_empty() {
            break;
        }
        let distance = usize::from(u16::from_le_bytes([byte(&mut data)?, byte(&mut data)?]));
        let count = length(&mut data, token & 15)? + 4;
        let start = output.len().checked_sub(distance)?;
        if distance == 0 || output.len() + count > size {
            return None;
        }
        // Source and target overlap when a short pattern repeats.
        for index in start..start + count {
            output.push(output[index]);
        }
    }
    Some(output)
}

struct Reader<'a> {
    aux: Lanes<'a>,
    main: Lanes<'a>,
    strings: Vec<String>,
    lengths: std::slice::Iter<'a, [u8; 4]>,
    types: std::slice::Iter<'a, u8>,
}

impl Reader<'_> {
    fn kind(&mut self) -> Result<(u8, u8), ContentError> {
        let value = *self.types.next().ok_or_else(damaged)?;
        let flag = if value & 0x80 == 0 {
            0
        } else {
            *self.types.next().ok_or_else(damaged)?
        };
        if value & 0x40 != 0 {
            return Err(unsupported());
        }
        Ok((value & 0x3F, flag))
    }

    fn string(&mut self) -> Result<String, ContentError> {
        self.main.index()?.map_or_else(
            || Ok(String::new()),
            |index| self.strings.get(index).cloned().ok_or_else(damaged),
        )
    }

    fn node(
        &mut self,
        (kind, flag): (u8, u8),
        aux: bool,
        depth: usize,
    ) -> Result<Node, ContentError> {
        if depth > MAX_DEPTH {
            return Err(ContentError::new("KV3 data is nested too deeply"));
        }
        let value = match kind {
            kind::NULL
            | kind::TRUE
            | kind::FALSE
            | kind::INT64_ZERO
            | kind::INT64_ONE
            | kind::DOUBLE_ZERO
            | kind::DOUBLE_ONE => Value::Constant,
            kind::STRING => Value::Text(self.string()?),
            kind::OBJECT => {
                let count = self.lengths.next().ok_or_else(damaged)?;
                let mut members = Vec::new();
                for _ in 0..i32::from_le_bytes(*count) {
                    let member = self.kind()?;
                    members.push((self.string()?, self.node(member, false, depth + 1)?));
                }
                Value::Object(members)
            }
            kind::ARRAY => {
                let mut items = Vec::new();
                for _ in 0..self.main.index()?.unwrap_or(0) {
                    let item = self.kind()?;
                    items.push(self.node(item, false, depth + 1)?);
                }
                Value::Array {
                    items,
                    shared: None,
                }
            }
            kind::TYPED_ARRAY | kind::TYPED_ARRAY_SHORT | kind::TYPED_ARRAY_AUX => {
                let count = if kind == kind::TYPED_ARRAY {
                    self.main.index()?.unwrap_or(0)
                } else {
                    usize::try_from(self.main.take(0)?).map_err(|_| damaged())?
                };
                if count > MAX_SIZE {
                    return Err(damaged());
                }
                let shared = self.kind()?;
                let mut items = Vec::new();
                for _ in 0..count {
                    items.push(self.node(shared, kind == kind::TYPED_ARRAY_AUX, depth + 1)?);
                }
                Value::Array {
                    items,
                    shared: Some(shared),
                }
            }
            _ => {
                let lane = lane_of(kind).ok_or_else(unsupported)?;
                let lanes = if aux { &mut self.aux } else { &mut self.main };
                Value::Bits(lanes.take(lane)?)
            }
        };
        Ok(Node { kind, flag, value })
    }
}

#[derive(Debug)]
pub(crate) struct Document {
    format: [u8; 16],
    pub(crate) root: Node,
}

impl Document {
    pub(crate) fn parse(data: &[u8]) -> Result<Self, ContentError> {
        let (header, body) = data.split_at_checked(HEADER_SIZE).ok_or_else(damaged)?;
        let field = |offset| size_at(header, offset);
        if u32_at(header, 0)? != MAGIC {
            return Err(unsupported());
        }
        let method = u32_at(header, 20)?;
        // Dictionaries and binary blobs do not occur in data files.
        if header[24..26] != [0, 0] || field(56)? != 0 {
            return Err(unsupported());
        }
        let packed = |raw, packed| field(if method == 0 { raw } else { packed });
        let (first, rest) = body.split_at_checked(packed(72, 76)?).ok_or_else(damaged)?;
        let second = rest.get(..packed(80, 84)?).ok_or_else(damaged)?;
        let first = unpack(method, first, field(72)?)?;
        let second = unpack(method, second, field(80)?)?;

        let mut aux = Lanes::new(&first, 0, [field(28)?, field(64)?, field(32)?, field(36)?])?;
        let count = aux.index()?.unwrap_or(0);
        let strings = (0..count).map(|_| aux.text()).collect::<Result<_, _>>()?;
        let lengths_end = 4 * field(108)?;
        let main = [field(88)?, field(92)?, field(96)?, field(100)?];
        let main = Lanes::new(&second, lengths_end, main)?;
        let types_end = main.end[3] + field(40)?;
        if second.get(types_end..) != Some(&TRAILER) {
            return Err(damaged());
        }
        let types = second[main.end[3]..types_end].iter();
        let lengths = second[..lengths_end].as_chunks().0.iter();
        let mut reader = Reader {
            aux,
            main,
            strings,
            lengths,
            types,
        };
        let kind = reader.kind()?;
        let root = reader.node(kind, false, 0)?;
        let unread = reader.types.len() + reader.lengths.len();
        if unread != 0 || !reader.main.done() || !reader.aux.done() {
            return Err(damaged());
        }
        let format = *header[4..].first_chunk().ok_or_else(damaged)?;
        Ok(Self { format, root })
    }

    /// Encode the document, with the hash that recipes use: SHA-256 of the format ID and both
    /// buffers before compression. Compressed bytes can differ between library versions.
    pub(crate) fn write(&self) -> Result<(Vec<u8>, [u8; 32]), ContentError> {
        let mut writer = Writer::default();
        writer.kind(self.root.kind, self.root.flag);
        writer.node(&self.root, false)?;
        // The string table shares the auxiliary lanes with typed-array items.
        let text = std::mem::take(&mut writer.aux[0]);
        writer.aux[0] = std::mem::take(&mut writer.text);
        writer.aux[0].extend(text);
        let count = u32::try_from(writer.strings.len()).map_err(|_| damaged())?;
        writer.aux[2].splice(..0, count.to_le_bytes());

        let mut first = Vec::new();
        join(&mut first, &writer.aux);
        let mut second = writer.lengths.concat();
        join(&mut second, &writer.main);
        second.extend(&writer.types);
        second.extend(TRAILER);
        let pack = |data: &[u8]| {
            ruzstd::encoding::compress_to_vec(data, ruzstd::encoding::CompressionLevel::Fastest)
        };
        let (packed_first, packed_second) = (pack(&first), pack(&second));

        let objects = writer.lengths.len();
        let mut output = MAGIC.to_le_bytes().to_vec();
        output.extend(self.format);
        let put = |output: &mut Vec<u8>, values: &[usize]| {
            for value in values {
                let value = u32::try_from(*value).map_err(|_| damaged())?;
                output.extend(value.to_le_bytes());
            }
            Ok::<_, ContentError>(())
        };
        let (aux, main) = (&writer.aux, &writer.main);
        let (aux_4, aux_8) = (aux[2].len() / 4, aux[3].len() / 8);
        put(
            &mut output,
            &[2, 0, aux[0].len(), aux_4, aux_8, writer.types.len()],
        )?;
        for count in [objects, writer.arrays] {
            output.extend(u16::try_from(count).unwrap_or(u16::MAX).to_le_bytes());
        }
        let packed = packed_first.len() + packed_second.len();
        put(&mut output, &[first.len() + second.len(), packed, 0, 0])?;
        put(
            &mut output,
            &[aux[1].len() / 2, 0, first.len(), packed_first.len()],
        )?;
        put(&mut output, &[second.len(), packed_second.len()])?;
        for (lane, values) in main.iter().enumerate() {
            put(&mut output, &[values.len() >> lane])?;
        }
        put(
            &mut output,
            &[writer.nodes, objects, writer.arrays, writer.items],
        )?;
        output.extend(packed_first);
        output.extend(packed_second);
        let hash = Sha256::new()
            .chain_update(self.format)
            .chain_update(first)
            .chain_update(second);
        Ok((output, hash.finalize().into()))
    }
}

fn join(output: &mut Vec<u8>, lanes: &[Vec<u8>; 4]) {
    for (lane, values) in lanes.iter().enumerate() {
        if !values.is_empty() {
            output.resize(output.len().next_multiple_of(1 << lane), 0);
            output.extend(values);
        }
    }
}

#[derive(Default)]
struct Writer<'a> {
    strings: HashMap<&'a str, i32>,
    text: Vec<u8>,
    lengths: Vec<[u8; 4]>,
    types: Vec<u8>,
    main: [Vec<u8>; 4],
    aux: [Vec<u8>; 4],
    nodes: usize,
    arrays: usize,
    items: usize,
}

impl<'a> Writer<'a> {
    fn kind(&mut self, kind: u8, flag: u8) {
        if flag == 0 {
            self.types.push(kind);
        } else {
            self.types.extend([kind | 0x80, flag]);
        }
    }

    fn string(&mut self, text: &'a str) -> Result<(), ContentError> {
        let next = i32::try_from(self.strings.len()).map_err(|_| damaged())?;
        let index = if text.is_empty() {
            -1
        } else {
            *self.strings.entry(text).or_insert_with(|| {
                self.text.extend(text.as_bytes());
                self.text.push(0);
                next
            })
        };
        self.main[2].extend(index.to_le_bytes());
        Ok(())
    }

    fn node(&mut self, node: &'a Node, aux: bool) -> Result<(), ContentError> {
        self.nodes += 1;
        match &node.value {
            Value::Constant => {}
            Value::Text(text) => self.string(text)?,
            Value::Bits(bits) => {
                let lane = lane_of(node.kind).ok_or_else(unsupported)?;
                let lanes = if aux { &mut self.aux } else { &mut self.main };
                lanes[lane].extend(&bits.to_le_bytes()[..1 << lane]);
            }
            Value::Object(members) => {
                let count = i32::try_from(members.len()).map_err(|_| damaged())?;
                self.lengths.push(count.to_le_bytes());
                for (name, child) in members {
                    self.kind(child.kind, child.flag);
                    self.string(name)?;
                    self.node(child, false)?;
                }
            }
            Value::Array { items, shared } => {
                self.arrays += 1;
                self.items += items.len();
                if matches!(node.kind, kind::TYPED_ARRAY_SHORT | kind::TYPED_ARRAY_AUX) {
                    self.main[0].push(items.len().try_into().map_err(|_| damaged())?);
                } else {
                    let count = i32::try_from(items.len()).map_err(|_| damaged())?;
                    self.main[2].extend(count.to_le_bytes());
                }
                if let Some((kind, flag)) = shared {
                    self.kind(*kind, *flag);
                }
                for item in items {
                    if shared.is_none() {
                        self.kind(item.kind, item.flag);
                    }
                    self.node(item, node.kind == kind::TYPED_ARRAY_AUX)?;
                }
            }
        }
        Ok(())
    }
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    const SOURCE: &[u8] = include_bytes!("../../shared/fixtures/recipe/source.vdata_c");

    #[test]
    fn a_file_round_trips() {
        let document = Document::parse(crate::resource::data(SOURCE).unwrap()).unwrap();
        let (data, hash) = document.write().unwrap();
        let again = Document::parse(&data).unwrap();
        assert_eq!(again.root, document.root);
        assert_eq!(again.write().unwrap().1, hash);
        let file = crate::resource::replace_data(SOURCE, &data).unwrap();
        assert_eq!(crate::resource::data(&file).unwrap(), data);
    }

    #[test]
    fn damaged_files_fail_without_a_panic() {
        let data = crate::resource::data(SOURCE).unwrap();
        for len in 0..data.len() {
            assert!(Document::parse(&data[..len]).is_err(), "cut at {len}");
        }
        for index in 0..data.len() {
            let mut changed = data.to_vec();
            changed[index] ^= 0x55;
            let _ = Document::parse(&changed);
        }
    }

    #[test]
    fn lz4_repeats_overlapping_patterns() {
        // One literal, then ten copies from distance one, then a final literal.
        assert_eq!(
            unpack_lz4(&[0x16, b'a', 1, 0, 0x10, b'b'], 12).unwrap(),
            b"aaaaaaaaaaab"
        );
        assert!(unpack_lz4(&[0x16, b'a', 2, 0], 11).is_none());
        assert!(unpack_lz4(&[0x16, b'a', 1, 0], 5).is_none());
        assert!(unpack_lz4(&[0xF0], 5).is_none());
    }
}
