//! The servers the player last joined, newest first.
//!
//! Only the server's ID, its name and the time are kept: never a password or a Steam address.

use serde::{Deserialize, Serialize};

use crate::invite::ServerId;
use crate::server::clean_name;

/// How many servers are remembered.
const LIMIT: usize = 5;

/// A server that the player joined.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct Recent {
    pub(crate) id: ServerId,
    pub(crate) name: String,
    /// Seconds since 1970 when the player last joined.
    pub(crate) used: u64,
}

/// The saved form. A server's name comes from a stranger, so it is cleaned again on the way in.
#[derive(Serialize, Deserialize)]
struct Entry {
    id: String,
    name: String,
    used: u64,
}

/// Put a server that was just joined at the front.
pub(crate) fn remember(list: &mut Vec<Recent>, id: ServerId, name: &str, used: u64) {
    forget(list, &id);
    let name = clean_name(name);
    list.insert(0, Recent { id, name, used });
    list.truncate(LIMIT);
}

pub(crate) fn forget(list: &mut Vec<Recent>, id: &ServerId) {
    list.retain(|other| other.id != *id);
}

pub(crate) fn encode(list: &[Recent]) -> String {
    let entry = |recent: &Recent| {
        serde_json::json!(Entry {
            id: recent.id.as_str().to_owned(),
            name: clean_name(&recent.name),
            used: recent.used,
        })
    };
    serde_json::Value::Array(list.iter().map(entry).collect()).to_string()
}

/// Read a saved list. Entries that cannot be read are left out.
pub(crate) fn decode(text: &str) -> Vec<Recent> {
    let entries: Vec<serde_json::Value> = serde_json::from_str(text).unwrap_or_default();
    let mut list: Vec<Recent> = Vec::new();
    for entry in entries {
        let Ok(entry) = serde_json::from_value::<Entry>(entry) else {
            continue;
        };
        let Some(id) = ServerId::from_id(&entry.id) else {
            continue;
        };
        if list.len() < LIMIT && !list.iter().any(|other| other.id == id) {
            list.push(Recent {
                id,
                name: clean_name(&entry.name),
                used: entry.used,
            });
        }
    }
    list
}

/// How long ago a server was joined, in words.
pub(crate) fn age(used: u64, now: u64) -> String {
    let seconds = now.saturating_sub(used);
    match (seconds / 3600, seconds / 86_400) {
        (0, _) => "just now".to_owned(),
        (hours, 0) => format!("{hours} h ago"),
        (_, 1) => "1 day ago".to_owned(),
        (_, days) => format!("{days} days ago"),
    }
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    /// A synthetic ID made of one letter.
    fn id(letter: char) -> ServerId {
        ServerId::from_id(&letter.to_string().repeat(12)).unwrap()
    }

    fn names(list: &[Recent]) -> Vec<&str> {
        list.iter().map(|recent| recent.name.as_str()).collect()
    }

    fn filled(letters: &str) -> Vec<Recent> {
        let mut list = Vec::new();
        for (time, letter) in (1..).zip(letters.chars()) {
            remember(&mut list, id(letter), &letter.to_string(), time);
        }
        list
    }

    #[test]
    fn the_newest_server_comes_first_and_only_once() {
        let mut list = filled("abc");
        assert_eq!(names(&list), ["c", "b", "a"]);
        remember(&mut list, id('a'), "renamed", 9);
        assert_eq!(names(&list), ["renamed", "c", "b"]);
        assert_eq!(list[0].used, 9);
    }

    #[test]
    fn five_servers_are_kept() {
        assert_eq!(names(&filled("abcdefg")), ["g", "f", "e", "d", "c"]);
    }

    #[test]
    fn a_server_can_be_forgotten() {
        let mut list = filled("abc");
        forget(&mut list, &id('b'));
        assert_eq!(names(&list), ["c", "a"]);
        forget(&mut list, &id('z'));
        assert_eq!(names(&list), ["c", "a"]);
    }

    #[test]
    fn a_saved_list_is_read_back() {
        let mut list = filled("abc");
        list[0].name = "Quotes \" and \\ and ünïcode".to_owned();
        assert_eq!(decode(&encode(&list)), list);
        assert_eq!(decode(&encode(&[])), []);
    }

    #[test]
    fn only_the_id_name_and_time_are_saved() {
        let saved: serde_json::Value = serde_json::from_str(&encode(&filled("a"))).unwrap();
        let entry = saved[0].as_object().unwrap();
        assert_eq!(entry.keys().collect::<Vec<_>>(), ["id", "name", "used"]);
    }

    #[test]
    fn damaged_data_gives_an_empty_or_shorter_list() {
        let deep = "[".repeat(100_000);
        for text in ["", "nonsense", "{}", "null", "42", "[{\"id\":", &deep] {
            assert_eq!(decode(text), [], "{}", text.len());
        }
        let good = r#"{"id":"aaaaaaaaaaaa","name":"good","used":1,"later":true}"#;
        let text = format!(
            r#"[1, null, "text", {{}}, {{"id":"short","name":"x","used":1}},
            {{"id":"bbbbbbbbbbbb","name":7,"used":1}},
            {{"id":"cccccccccccc","name":"x","used":-1}},
            {{"id":"dddddddddddd","name":"x"}},
            {good}, {good}]"#
        );
        assert_eq!(names(&decode(&text)), ["good"]);
    }

    #[test]
    fn saved_names_and_the_length_are_checked_again() {
        let entries: Vec<String> = "abcdefg"
            .chars()
            .map(|letter| {
                let id = letter.to_string().repeat(12);
                let name = format!("\\u0007\\n{}", "n".repeat(60));
                format!(r#"{{"id":"{id}","name":"{name}","used":1}}"#)
            })
            .collect();
        let list = decode(&format!("[{}]", entries.join(",")));
        assert_eq!(list.len(), 5);
        assert_eq!(list[0].id, id('a'));
        assert_eq!(list[0].name, "n".repeat(48));
    }

    #[test]
    fn the_age_is_told_in_words() {
        for (seconds, words) in [
            (0, "just now"),
            (3599, "just now"),
            (3600, "1 h ago"),
            (86_399, "23 h ago"),
            (86_400, "1 day ago"),
            (172_800, "2 days ago"),
        ] {
            assert_eq!(age(1000, 1000 + seconds), words);
        }
        assert_eq!(age(1000, 0), "just now", "the clock went back");
    }
}
