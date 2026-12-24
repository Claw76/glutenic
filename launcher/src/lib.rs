//! Glutenic Launcher: a small launcher for modded Deadlock servers.

pub mod app;
pub mod flow;
pub mod fsutil;
pub mod gameinfo;
pub mod http;
pub mod invite;
pub mod kv3;
pub mod launch;
pub mod maps;
pub mod modpack;
pub mod recent;
pub mod recipe;
pub mod resource;
pub mod server;
pub mod steam;
pub mod theme;
pub mod update;
pub mod vpk;

/// Run the Rune desktop application.
pub fn run() {
    app::run();
}
