//! Builds a server's startup pack from its recipe and the player's own game files.
//!
//! Each server has its own folder in the cache with its files and one finished pack, so nothing
//! from one server ends up in another's pack.

use std::collections::BTreeMap;
use std::fs;
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc;
use std::thread;

use thiserror::Error;

use crate::fsutil::{cache_dir, write_atomic};
use crate::http::{self, CancelToken, HttpError};
use crate::invite::ServerId;
use crate::launch::Target;
use crate::maps::{self, MapEntry, MapError, MapStage, VerifiedMap, encode_hex as to_hex};
use crate::modpack::sha256_bytes;
use crate::recipe::{self, Base, ContentError, FileEntry, Recipe};
use crate::vpk::{self, Vpk};

const FORMAT: u32 = 1;
const MAX_MANIFEST_SIZE: usize = 16 * 1024;
const MAX_NAME_LENGTH: usize = 48;
const MAX_BASE_SIZE: usize = 64 * 1024 * 1024;
/// The server answers at most 32 requests at once, from all players together.
const PARALLEL_DOWNLOADS: usize = 8;
const BOOTSTRAP_URL: &str = "https://api.deadworks.net/api/bootstrap/v";

#[derive(Debug, Error)]
pub enum ServerError {
    #[error("Download cancelled.")]
    Cancelled,
    #[error("The server is still starting. Try again in a moment.")]
    Starting,
    #[error("Cannot reach the server. Is it running? {0}")]
    Unreachable(HttpError),
    #[error("Cannot download the Deadworks client files: {0}")]
    Bootstrap(HttpError),
    #[error("The server sent an invalid answer.")]
    InvalidManifest,
    #[error("This server needs a newer Glutenic Launcher.")]
    NewerFormat,
    #[error(
        "The server runs Deadlock build {server}, but you have {installed}. Update the older one."
    )]
    GameBuild { server: u32, installed: u32 },
    #[error("A file from the server is incomplete or damaged. Try again.")]
    Integrity,
    #[error(transparent)]
    Content(#[from] ContentError),
    #[error(transparent)]
    Map(#[from] MapError),
    #[error("Cannot save the server's files at {path}: {source}")]
    Cache { path: PathBuf, source: io::Error },
}

type Result<T, E = ServerError> = std::result::Result<T, E>;

/// What a download is doing right now.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Progress {
    Connecting,
    Checking,
    /// The total is 0 when the size is not known.
    Downloading {
        received: usize,
        total: usize,
    },
    Building,
    CheckingMaps,
    DownloadingMap {
        received: u64,
        total: u64,
    },
    ExtractingMap {
        written: u64,
        total: u64,
    },
}

impl From<MapStage> for Progress {
    fn from(stage: MapStage) -> Self {
        match stage {
            MapStage::Downloading { received, total } => Self::DownloadingMap { received, total },
            MapStage::Extracting { written, total } => Self::ExtractingMap { written, total },
        }
    }
}

/// A finished pack for one game folder. Its files match the hashes that the server named.
pub(crate) struct Pack {
    pub(crate) server: Server,
    pub(crate) game: PathBuf,
    pub(crate) bytes: Vec<u8>,
    /// Maps that are already downloaded.
    pub(crate) maps: Vec<VerifiedMap>,
    /// Maps that the current match does not use, still to be downloaded.
    pub(crate) later: Vec<MapEntry>,
    pub(crate) map_cache: PathBuf,
}

/// A server and what it said about itself.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Server {
    pub(crate) id: ServerId,
    pub(crate) manifest: Manifest,
}

impl Server {
    /// A synthetic server for interface previews and tests.
    pub(crate) fn sample(name: &str, password_required: bool) -> Option<Self> {
        Some(Self {
            id: ServerId::parse("GLTN-ABCD-EFGH-2345-M").ok()?,
            manifest: Manifest {
                name: name.to_owned(),
                connect: "[A:1:1:1]".to_owned(),
                password_required,
                recipe: FileEntry {
                    sha256: [0; 32],
                    size: 0,
                },
                maps_in_use: None,
            },
        })
    }
}

/// The current state of a server.
#[derive(Debug, Clone, PartialEq, Eq, serde::Deserialize)]
pub(crate) struct Manifest {
    pub(crate) name: String,
    connect: String,
    pub(crate) password_required: bool,
    pub(crate) recipe: FileEntry,
    /// The maps needed to join right now. Older servers do not say, so all of them are.
    maps_in_use: Option<Vec<String>>,
}

impl Manifest {
    pub(crate) fn needs_map(&self, id: &str) -> bool {
        let in_use = self.maps_in_use.as_ref();
        in_use.is_none_or(|maps| maps.iter().any(|map| map == id))
    }

    fn parse(json: &[u8]) -> Result<Self> {
        #[derive(serde::Deserialize)]
        struct Head {
            format: u32,
        }
        let head: Head = serde_json::from_slice(json).map_err(|_| ServerError::InvalidManifest)?;
        if head.format != FORMAT {
            return Err(ServerError::NewerFormat);
        }
        let mut manifest: Self =
            serde_json::from_slice(json).map_err(|_| ServerError::InvalidManifest)?;
        if !is_steam_address(&manifest.connect) || manifest.recipe.size > recipe::MAX_RECIPE_SIZE {
            return Err(ServerError::InvalidManifest);
        }
        manifest.name = clean_name(&manifest.name);
        Ok(manifest)
    }

    pub(crate) fn target(&self, password: Option<String>) -> Target {
        Target::new(self.connect.clone(), password)
    }
}

/// A server's own name, without control characters and at most 48 characters long.
pub(crate) fn clean_name(name: &str) -> String {
    let name = name.chars().filter(|c| !c.is_control());
    name.take(MAX_NAME_LENGTH).collect()
}

/// Whether this is `[A:1:account:instance]`. The text ends up in a game command.
fn is_steam_address(text: &str) -> bool {
    let inner = text
        .strip_prefix("[A:1:")
        .and_then(|rest| rest.strip_suffix(']'));
    let Some((account, instance)) = inner.and_then(|inner| inner.split_once(':')) else {
        return false;
    };
    let number = |text: &str| {
        let digits = !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_digit());
        digits.then(|| text.parse::<u32>().ok()).flatten()
    };
    number(account).is_some_and(|account| account != 0)
        && number(instance).is_some_and(|instance| instance < 1 << 20)
}

/// Ask the server for its current address and content.
pub(crate) fn manifest(id: &ServerId, cancel: &CancelToken) -> Result<Manifest> {
    let url = format!("{}/manifest.json", id.url());
    Manifest::parse(&download(&url, MAX_MANIFEST_SIZE, cancel, &mut |_| {})?)
}

fn download(
    url: &str,
    max_size: usize,
    cancel: &CancelToken,
    received: &mut dyn FnMut(usize),
) -> Result<Vec<u8>> {
    http::get(url, max_size, cancel, received).map_err(|error| match error {
        HttpError::Cancelled => ServerError::Cancelled,
        HttpError::Status(status) if status.ends_with("503") => ServerError::Starting,
        HttpError::Size => ServerError::Integrity,
        HttpError::Start(_) | HttpError::Status(_) | HttpError::Connection(_) => {
            ServerError::Unreachable(error)
        }
    })
}

/// Reads a URL of at most this many bytes, and reports how many have arrived.
type Fetch<'a> = dyn Fn(&str, usize, &mut dyn FnMut(usize)) -> Result<Vec<u8>> + Sync + 'a;

/// Download what is missing and build the pack. This does not touch the game folder.
/// Maps that the current match does not use are left for `obtain_map`.
pub(crate) fn prepare(
    server: Server,
    game: &Path,
    cancel: &CancelToken,
    progress: &mut dyn FnMut(Progress),
) -> Result<Pack> {
    let source = Source {
        url: server.id.url(),
        cache: cache_dir(),
        folder: cache_dir().join("servers").join(server.id.as_str()),
        fetch: &|url, max_size, received| download(url, max_size, cancel, received),
    };
    let (recipe, bytes) = source.pack(&server.manifest, game, progress)?;
    progress(Progress::CheckingMaps);
    let map_cache = maps::default_cache_dir();
    let (mut maps, mut later) = (Vec::new(), Vec::new());
    for entry in recipe.maps()? {
        if server.manifest.needs_map(&entry.id) {
            maps.push(obtain_map(&map_cache, game, entry, cancel, progress)?);
        } else {
            match maps::find(&map_cache, game, &entry)? {
                Some(map) => maps.push(map),
                None => later.push(entry),
            }
        }
    }
    if cancel.is_cancelled() {
        return Err(ServerError::Cancelled);
    }
    Ok(Pack {
        server,
        game: game.to_owned(),
        bytes,
        maps,
        later,
        map_cache,
    })
}

/// Find or download a map. This does not touch the game folder.
pub(crate) fn obtain_map(
    cache: &Path,
    game: &Path,
    entry: MapEntry,
    cancel: &CancelToken,
    progress: &mut dyn FnMut(Progress),
) -> Result<VerifiedMap> {
    let report = &mut |stage: MapStage| {
        if cancel.is_cancelled() {
            return Err(MapError::Cancelled);
        }
        progress(stage.into());
        Ok(())
    };
    Ok(maps::obtain(cache, game, entry, cancel, report)?)
}

/// `ServerVersion` from the game's `steam.inf`.
fn installed_build(citadel: &Path) -> Result<u32> {
    let path = citadel.join("steam.inf");
    let build = fs::read_to_string(&path).ok().and_then(|text| {
        let version = text
            .lines()
            .find_map(|line| line.strip_prefix("ServerVersion="));
        version.and_then(|version| version.trim().parse().ok())
    });
    build.ok_or_else(|| {
        ContentError::new(format!(
            "Cannot read the game version from {}",
            path.display()
        ))
        .into()
    })
}

/// News from a download thread.
enum Loaded {
    /// This many more bytes arrived.
    Part(usize),
    File([u8; 32], Result<Vec<u8>>),
}

struct Source<'a> {
    url: String,
    /// Shared by all servers.
    cache: PathBuf,
    /// Only this server's files.
    folder: PathBuf,
    fetch: &'a Fetch<'a>,
}

impl Source<'_> {
    /// Return the recipe and the finished pack. Reuses the last pack if nothing changed.
    fn pack(
        &self,
        manifest: &Manifest,
        game: &Path,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<(Recipe, Vec<u8>)> {
        progress(Progress::Checking);
        let citadel = game.join("citadel");
        let installed = installed_build(&citadel)?;
        let json = self.file("recipe.json", manifest.recipe, &mut |_| {})?;
        let recipe = Recipe::parse(&json)?;
        if recipe.game_build != installed {
            return Err(ServerError::GameBuild {
                server: recipe.game_build,
                installed,
            });
        }
        // The version changes when the launcher may build packs differently.
        let made_from = format!(
            "{} {}\n",
            to_hex(&manifest.recipe.sha256),
            env!("CARGO_PKG_VERSION")
        );
        let (pack_path, note_path) = (self.folder.join("pack.vpk"), self.folder.join("pack.txt"));
        if let (Ok(bytes), Ok(note)) = (fs::read(&pack_path), fs::read_to_string(&note_path))
            && note == format!("{made_from}{}\n", to_hex(&sha256_bytes(&bytes)))
        {
            return Ok((recipe, bytes));
        }

        let mut files = self.downloads(&recipe, progress)?;
        progress(Progress::Building);
        let paks = Vpk::open(&citadel.join("pak01_dir.vpk"))?;
        files.extend(recipe.apply(|name| paks.read(name))?);
        let bytes = vpk::build(&files)?;
        // The note goes last: without it, a half-written pack is built again.
        let note = format!("{made_from}{}\n", to_hex(&sha256_bytes(&bytes)));
        save(&pack_path, &bytes)?;
        save(&note_path, note.as_bytes())?;
        self.remove_old_files(&recipe);
        Ok((recipe, bytes))
    }

    /// The Deadworks client files with the server's own files on top.
    fn downloads(
        &self,
        recipe: &Recipe,
        progress: &mut dyn FnMut(Progress),
    ) -> Result<BTreeMap<String, Vec<u8>>> {
        let mut files = BTreeMap::new();
        if let Some(base) = &recipe.base {
            let vpk = Vpk::open(&self.base(*base, progress)?)?;
            for name in vpk.names() {
                files.insert(name.clone(), vpk.read(name)?);
            }
        }
        // Files with the same content have the same name in the cache, so load each one once.
        let mut entries: Vec<_> = recipe.files.values().copied().collect();
        entries.sort_unstable_by_key(|entry| entry.sha256);
        entries.dedup();
        let loaded = self.load_all(&entries, progress)?;
        for (path, entry) in &recipe.files {
            let data = loaded.get(&entry.sha256).ok_or(ServerError::Integrity)?;
            files.insert(path.clone(), data.clone());
        }
        Ok(files)
    }

    /// Load several files at once, because most of them are tiny and only wait for the network.
    /// After an error, no further file is started.
    fn load_all(
        &self,
        entries: &[FileEntry],
        progress: &mut dyn FnMut(Progress),
    ) -> Result<BTreeMap<[u8; 32], Vec<u8>>> {
        let total = entries.iter().map(|entry| entry.size).sum();
        let (next, failed) = (AtomicUsize::new(0), AtomicBool::new(false));
        let (sender, messages) = mpsc::channel();
        thread::scope(|scope| {
            for _ in 0..PARALLEL_DOWNLOADS.min(entries.len()) {
                let (sender, next, failed) = (sender.clone(), &next, &failed);
                scope.spawn(move || {
                    while !failed.load(Ordering::Relaxed)
                        && let Some(entry) = entries.get(next.fetch_add(1, Ordering::Relaxed))
                    {
                        let name = format!("files/{}", to_hex(&entry.sha256));
                        let mut before = 0;
                        let result = self.file(&name, *entry, &mut |received| {
                            let _ = sender.send(Loaded::Part(received - before));
                            before = received;
                        });
                        failed.fetch_or(result.is_err(), Ordering::Relaxed);
                        let _ = sender.send(Loaded::File(entry.sha256, result));
                    }
                });
            }
            // The loop below ends when the last thread drops its sender.
            drop(sender);
            let (mut files, mut received) = (BTreeMap::new(), 0);
            let mut error = None;
            for message in messages {
                match message {
                    Loaded::Part(size) => {
                        received += size;
                        progress(Progress::Downloading { received, total });
                    }
                    Loaded::File(hash, Ok(data)) => {
                        files.insert(hash, data);
                    }
                    Loaded::File(_, Err(problem)) => error = error.or(Some(problem)),
                }
            }
            error.map_or(Ok(files), Err)
        })
    }

    /// A file from the server. The cached copy is used only if its hash still matches.
    fn file(
        &self,
        name: &str,
        entry: FileEntry,
        received: &mut dyn FnMut(usize),
    ) -> Result<Vec<u8>> {
        let path = self.folder.join(name);
        let matches = |data: &[u8]| data.len() == entry.size && sha256_bytes(data) == entry.sha256;
        if let Ok(data) = fs::read(&path)
            && matches(&data)
        {
            return Ok(data);
        }
        let data = (self.fetch)(&format!("{}/{name}", self.url), entry.size, received)?;
        if !matches(&data) {
            return Err(ServerError::Integrity);
        }
        save(&path, &data)?;
        Ok(data)
    }

    /// Path of the unpacked Deadworks client files, always from Deadworks itself.
    fn base(&self, base: Base, progress: &mut dyn FnMut(Progress)) -> Result<PathBuf> {
        let name = format!("{}.vpk", to_hex(&base.sha256));
        let path = self.cache.join("bootstrap").join(name);
        if fs::read(&path).is_ok_and(|data| sha256_bytes(&data) == base.sha256) {
            return Ok(path);
        }
        progress(Progress::Downloading {
            received: 0,
            total: 0,
        });
        let url = format!("{BOOTSTRAP_URL}/{}.vpk.bz2", base.version);
        let packed = (self.fetch)(&url, MAX_BASE_SIZE, &mut |_| {}).map_err(|error| {
            if let ServerError::Unreachable(error) = error {
                ServerError::Bootstrap(error)
            } else {
                error
            }
        })?;
        let mut data = Vec::new();
        bzip2::read::BzDecoder::new(packed.as_slice())
            .take(MAX_BASE_SIZE as u64)
            .read_to_end(&mut data)
            .map_err(|_| ServerError::Integrity)?;
        if sha256_bytes(&data) != base.sha256 {
            return Err(ServerError::Integrity);
        }
        save(&path, &data)?;
        Ok(path)
    }

    /// Delete downloads that the current recipe no longer uses. Failures only cost space.
    fn remove_old_files(&self, recipe: &Recipe) {
        let entries = fs::read_dir(self.folder.join("files"));
        for file in entries.into_iter().flatten().flatten() {
            let name = file.file_name();
            let used = |entry: &FileEntry| name.to_str() == Some(&to_hex(&entry.sha256));
            if !recipe.files.values().any(used) {
                let _ = fs::remove_file(file.path());
            }
        }
    }
}

fn save(path: &Path, data: &[u8]) -> Result<()> {
    fs::create_dir_all(path.parent().unwrap_or(path))
        .and_then(|()| write_atomic(path, &path.with_extension("tmp"), data, false))
        .map_err(|source| ServerError::Cache {
            path: path.to_owned(),
            source,
        })
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;
    use std::sync::Mutex;

    const SOURCE: &[u8] = include_bytes!("../../shared/fixtures/recipe/source.vdata_c");
    const DATA: &str = include_str!("../../shared/fixtures/recipe/recipe.json");
    const ABILITIES: &str = "scripts/abilities.vdata_c";
    const SCRIPT: &str = "panorama/scripts/a.vjs_c";

    fn hash(data: &[u8]) -> String {
        to_hex(&sha256_bytes(data))
    }

    fn manifest_json(recipe: &[u8]) -> String {
        format!(
            r#"{{"format":1,"name":"Test\u0007 server","connect":"[A:1:123:456]",
            "password_required":true,"game_build":1,"later":"ignored",
            "recipe":{{"sha256":"{}","size":{}}}}}"#,
            hash(recipe),
            recipe.len()
        )
    }

    /// A web server and game in a temporary folder.
    struct World {
        temp: tempfile::TempDir,
        files: Mutex<BTreeMap<String, Vec<u8>>>,
        requests: Mutex<Vec<String>>,
    }

    impl World {
        fn new() -> Self {
            let temp = tempfile::tempdir().unwrap();
            let citadel = temp.path().join("game/citadel");
            fs::create_dir_all(&citadel).unwrap();
            fs::write(
                citadel.join("steam.inf"),
                "ClientVersion=9\r\nServerVersion=1\r\n",
            )
            .unwrap();
            let paks = BTreeMap::from([(ABILITIES.to_owned(), SOURCE.to_vec())]);
            fs::write(citadel.join("pak01_dir.vpk"), vpk::build(&paks).unwrap()).unwrap();
            Self {
                temp,
                files: Mutex::default(),
                requests: Mutex::default(),
            }
        }

        fn serve(&self, url: &str, data: &[u8]) {
            self.files
                .lock()
                .unwrap()
                .insert(url.to_owned(), data.to_vec());
        }

        /// Serve a recipe with one script and return its manifest.
        fn publish(&self, script: &[u8], base: &str) -> Manifest {
            let entry = format!(
                r#""files": {{"{SCRIPT}":{{"sha256":"{}","size":{}}}}}{base}"#,
                hash(script),
                script.len()
            );
            let recipe = DATA.replace("\"files\": {}", &entry);
            self.serve("https://test/recipe.json", recipe.as_bytes());
            self.serve(&format!("https://test/files/{}", hash(script)), script);
            Manifest::parse(manifest_json(recipe.as_bytes()).as_bytes()).unwrap()
        }

        fn pack(&self, manifest: &Manifest) -> Result<BTreeMap<String, Vec<u8>>> {
            self.requests.lock().unwrap().clear();
            let source = Source {
                url: "https://test".to_owned(),
                cache: self.temp.path().join("cache"),
                folder: self.folder(),
                fetch: &|url, max_size, received| {
                    self.requests.lock().unwrap().push(url.to_owned());
                    let data = self.files.lock().unwrap().get(url).cloned();
                    let data = data.ok_or(ServerError::Starting)?;
                    assert!(data.len() <= max_size);
                    received(data.len());
                    Ok(data)
                },
            };
            let game = self.temp.path().join("game");
            let (_, bytes) = source.pack(manifest, &game, &mut |_| {})?;
            let path = self.temp.path().join("result.vpk");
            fs::write(&path, bytes).unwrap();
            let vpk = Vpk::open(&path).unwrap();
            Ok(vpk
                .names()
                .map(|n| (n.clone(), vpk.read(n).unwrap()))
                .collect())
        }

        fn folder(&self) -> PathBuf {
            self.temp.path().join("cache/servers/test")
        }
    }

    #[test]
    fn a_pack_is_built_once_and_again_after_a_change() {
        let world = World::new();
        let manifest = world.publish(b"one", "");
        let files = world.pack(&manifest).unwrap();
        assert_eq!(files.len(), 2);
        assert_eq!(files[SCRIPT], b"one");
        assert_ne!(files[ABILITIES], SOURCE);
        assert_eq!(world.requests.lock().unwrap().len(), 2);

        assert_eq!(world.pack(&manifest).unwrap(), files);
        assert!(
            world.requests.lock().unwrap().is_empty(),
            "everything is cached"
        );
        fs::write(world.folder().join("pack.vpk"), b"damaged").unwrap();
        assert_eq!(world.pack(&manifest).unwrap(), files);

        let manifest = world.publish(b"two", "");
        assert_eq!(world.pack(&manifest).unwrap()[SCRIPT], b"two");
        let left = fs::read_dir(world.folder().join("files")).unwrap().count();
        assert_eq!(left, 1, "old files are removed");
    }

    #[test]
    fn many_files_are_loaded_once_each_and_errors_stop_the_rest() {
        let world = World::new();
        let running = AtomicUsize::new(0);
        let most = AtomicUsize::new(0);
        let started = AtomicUsize::new(0);
        let entries: Vec<_> = (0..200_u32)
            .map(|number| FileEntry {
                sha256: sha256_bytes(&number.to_le_bytes()),
                size: 4,
            })
            .collect();
        let load = |broken: bool, folder: &str, progress: &mut dyn FnMut(Progress)| {
            started.store(0, Ordering::SeqCst);
            let fetch = |url: &str, _: usize, received: &mut dyn FnMut(usize)| {
                most.fetch_max(running.fetch_add(1, Ordering::SeqCst) + 1, Ordering::SeqCst);
                started.fetch_add(1, Ordering::SeqCst);
                let number = (0..200_u32).find(|n| url.ends_with(&hash(&n.to_le_bytes())));
                received(2);
                received(4);
                running.fetch_sub(1, Ordering::SeqCst);
                if broken {
                    return Err(ServerError::Starting);
                }
                Ok(number.unwrap().to_le_bytes().to_vec())
            };
            let source = Source {
                url: "https://test".to_owned(),
                cache: world.temp.path().to_owned(),
                folder: world.temp.path().join(folder),
                fetch: &fetch,
            };
            source.load_all(&entries, progress)
        };
        let mut seen = Vec::new();
        let files = load(false, "good", &mut |step| seen.push(step)).unwrap();
        assert_eq!(files.len(), 200);
        assert!(files.iter().all(|(hash, data)| sha256_bytes(data) == *hash));
        assert_eq!(started.load(Ordering::SeqCst), 200);
        assert!(most.load(Ordering::SeqCst) <= PARALLEL_DOWNLOADS);
        let end = Progress::Downloading {
            received: 800,
            total: 800,
        };
        assert_eq!((seen.len(), seen.last()), (400, Some(&end)));

        let result = load(true, "bad", &mut |_| {});
        assert!(matches!(result, Err(ServerError::Starting)));
        assert!(started.load(Ordering::SeqCst) <= PARALLEL_DOWNLOADS);
    }

    #[test]
    fn the_base_comes_from_deadworks_and_server_files_replace_it() {
        use bzip2::{Compression, read::BzEncoder};
        let world = World::new();
        let base = vpk::build(&BTreeMap::from([
            (SCRIPT.to_owned(), b"base".to_vec()),
            ("panorama/scripts/b.vjs_c".to_owned(), b"kept".to_vec()),
        ]))
        .unwrap();
        let mut packed = Vec::new();
        let mut encoder = BzEncoder::new(base.as_slice(), Compression::fast());
        encoder.read_to_end(&mut packed).unwrap();
        world.serve(
            "https://api.deadworks.net/api/bootstrap/v/7.vpk.bz2",
            &packed,
        );
        let pin = format!(r#", "base": {{"version": 7, "sha256": "{}"}}"#, hash(&base));
        let files = world.pack(&world.publish(b"ours", &pin)).unwrap();
        assert_eq!(files[SCRIPT], b"ours");
        assert_eq!(files["panorama/scripts/b.vjs_c"], b"kept");
        assert_eq!(files.len(), 3);

        let other = World::new();
        other.serve(
            "https://api.deadworks.net/api/bootstrap/v/7.vpk.bz2",
            &packed,
        );
        let wrong = pin.replace(&hash(&base), &"0".repeat(64));
        let result = other.pack(&other.publish(b"ours", &wrong));
        assert!(matches!(result, Err(ServerError::Integrity)));
    }

    #[test]
    fn wrong_files_and_builds_are_refused() {
        let world = World::new();
        let manifest = world.publish(b"one", "");
        world.serve(&format!("https://test/files/{}", hash(b"one")), b"bad");
        assert!(matches!(world.pack(&manifest), Err(ServerError::Integrity)));
        assert!(!world.folder().join("pack.vpk").exists());

        let steam_inf = world.temp.path().join("game/citadel/steam.inf");
        fs::write(steam_inf, "ServerVersion=2").unwrap();
        assert!(matches!(
            world.pack(&manifest),
            Err(ServerError::GameBuild {
                server: 1,
                installed: 2
            })
        ));
    }

    /// Build a pack from the real game files and write it to `GLUTENIC_TEST_PACK`.
    fn build_for_the_game(manifest: &Manifest, url: String, fetch: &Fetch<'_>) {
        let var = |name| PathBuf::from(std::env::var_os(name).unwrap());
        let temp = tempfile::tempdir().unwrap();
        let source = Source {
            url,
            cache: temp.path().to_owned(),
            folder: temp.path().join("server"),
            fetch,
        };
        let game = var("GLUTENIC_TEST_GAME");
        let (recipe, bytes) = source.pack(manifest, &game, &mut |_| {}).unwrap();
        assert!(!recipe.maps().unwrap().is_empty() || recipe.base.is_none());
        fs::write(var("GLUTENIC_TEST_PACK"), bytes).unwrap();
    }

    #[test]
    #[ignore = "server/engine-tests/test_content.py runs it with content from glutenic-host"]
    fn builds_a_pack_from_host_output() {
        let folder = PathBuf::from(std::env::var_os("GLUTENIC_TEST_CONTENT").unwrap());
        let recipe = fs::read(folder.join("glutenic-recipe.json")).unwrap();
        let json = manifest_json(&recipe);
        let manifest = Manifest::parse(json.as_bytes()).unwrap();
        build_for_the_game(&manifest, String::new(), &|name, _, _| {
            Ok(match name {
                "/recipe.json" => recipe.clone(),
                url if url.starts_with("https:") => {
                    return download(url, MAX_BASE_SIZE, &CancelToken::new(), &mut |_| {});
                }
                _ => fs::read(folder.join(name.trim_start_matches('/'))).unwrap(),
            })
        });
    }

    #[test]
    #[ignore = "server/engine-tests/test_join.py runs it with the invite of a real server"]
    fn builds_a_pack_from_a_real_server() {
        let invite = std::env::var("GLUTENIC_TEST_INVITE").unwrap();
        let id = ServerId::parse(&invite).unwrap();
        let cancel = CancelToken::new();
        let manifest = manifest(&id, &cancel).unwrap();
        assert!(manifest.password_required);
        build_for_the_game(&manifest, id.url(), &|url, max_size, received| {
            download(url, max_size, &cancel, received)
        });
    }

    #[test]
    fn manifests_are_checked() {
        let json = manifest_json(b"recipe");
        let manifest = Manifest::parse(json.as_bytes()).unwrap();
        assert_eq!(manifest.name, "Test server");
        assert!(manifest.password_required);
        assert!(
            manifest.needs_map("dl_harbor"),
            "older servers need all maps"
        );
        for (maps, needed) in [(r#"["dl_midtown"]"#, false), (r#"["dl_harbor"]"#, true)] {
            let json = json.replace("\"later\"", &format!("\"maps_in_use\":{maps},\"later\""));
            let manifest = Manifest::parse(json.as_bytes()).unwrap();
            assert_eq!(manifest.needs_map("dl_harbor"), needed);
        }
        let target = manifest.target(Some("pw".to_owned()));
        assert_eq!(target, Target::new("[A:1:123:456]", Some("pw".to_owned())));
        for (from, to) in [
            ("[A:1:123:456]", "[A:1:123:456];quit"),
            ("[A:1:123:456]", "[A:1:0:456]"),
            ("[A:1:123:456]", "[A:1:+123:456]"),
            ("[A:1:123:456]", "[A:1:123:1048576]"),
            ("[A:1:123:456]", "192.0.2.1:27015"),
            ("\"size\":6", "\"size\":99999999"),
            ("\"password_required\":true,", ""),
        ] {
            let result = Manifest::parse(json.replace(from, to).as_bytes());
            assert!(matches!(result, Err(ServerError::InvalidManifest)), "{to}");
        }
        let newer = json.replace("\"format\":1", "\"format\":2");
        assert!(matches!(
            Manifest::parse(newer.as_bytes()),
            Err(ServerError::NewerFormat)
        ));
    }
}
