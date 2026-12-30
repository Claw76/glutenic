//! Invite codes: `GLTN-XXXX-XXXX-XXXX-X`. The C# version is `server/plugin/Join/Invite.cs`.

use thiserror::Error;

const URL_PREFIX: &str = "GLUTENIC://JOIN/";
const CODE_TAG: &str = "GLTN";
const ALPHABET: &[u8; 32] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

/// Errors from reading an invite code.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Error)]
pub enum InviteError {
    #[error("An invite code starts with GLTN-.")]
    NotAnInvite,
    #[error("This invite code is incomplete or from an older version. Ask for a new one.")]
    WrongLength,
    #[error("The invite code has a typo.")]
    Typo,
}

/// The 12-character `OpenTunnel` ID of a server.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ServerId(String);

impl ServerId {
    const LENGTH: usize = 12;

    /// Read a `GLTN-...` code or `glutenic://join/...` link, ignoring case, spaces and dashes.
    pub fn parse(text: &str) -> Result<Self, InviteError> {
        let text = text.trim().to_ascii_uppercase();
        let code: String = text
            .strip_prefix(URL_PREFIX)
            .unwrap_or(&text)
            .chars()
            .filter(|ch| !ch.is_whitespace() && *ch != '-')
            .collect();
        let code = code
            .strip_prefix(CODE_TAG)
            .ok_or(InviteError::NotAnInvite)?;
        if code.chars().count() != Self::LENGTH + 1 {
            return Err(InviteError::WrongLength);
        }
        let mut check = 0;
        for byte in code.bytes() {
            let position = ALPHABET.iter().position(|other| *other == byte);
            check = double(check) ^ position.ok_or(InviteError::Typo)?;
        }
        // The last character must equal the doubled rest, which leaves 0.
        if check != 0 {
            return Err(InviteError::Typo);
        }
        Ok(Self(code[..Self::LENGTH].to_ascii_lowercase()))
    }

    /// Read a saved ID: the 12 characters alone, as [`Self::as_str`] returns them.
    #[must_use]
    pub fn from_id(id: &str) -> Option<Self> {
        let valid = |byte: u8| matches!(byte, b'a'..=b'z' | b'2'..=b'7');
        (id.len() == Self::LENGTH && id.bytes().all(valid)).then(|| Self(id.to_owned()))
    }

    /// The `GLTN-XXXX-XXXX-XXXX-X` code for this server, with its check character.
    #[must_use]
    pub fn invite(&self) -> String {
        let code = self.0.to_ascii_uppercase();
        let mut check = 0;
        for byte in code.bytes() {
            // Every ID character is in the alphabet.
            let position = ALPHABET.iter().position(|other| *other == byte);
            check = double(check) ^ position.unwrap_or_default();
        }
        let check = char::from(ALPHABET[double(check)]);
        let (first, rest) = code.split_at(4);
        let (second, third) = rest.split_at(4);
        format!("{CODE_TAG}-{first}-{second}-{third}-{check}")
    }

    #[must_use]
    pub fn as_str(&self) -> &str {
        &self.0
    }

    /// The server's public address, without a slash at the end.
    #[must_use]
    pub fn url(&self) -> String {
        format!("https://g.{}.opentunnel.xyz", self.0)
    }
}

/// Multiply by 2 in GF(32), with the polynomial x^5 + x^2 + 1.
const fn double(value: usize) -> usize {
    let value = value << 1;
    if value >= 32 {
        value ^ 0b10_0101
    } else {
        value
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn codes_match_the_shared_examples() {
        let examples = include_str!("../../shared/fixtures/invite.tsv");
        let mut count = 0;
        for line in examples.lines().filter(|line| !line.starts_with('#')) {
            let (id, code) = line.split_once('\t').unwrap();
            let expected = Ok(ServerId(id.to_owned()));
            for text in [
                code.to_owned(),
                format!(" {}\n", code.to_lowercase()),
                format!("glutenic://join/{code}"),
                format!("GLUTENIC://JOIN/ {}", code.replace('-', " ")),
            ] {
                assert_eq!(ServerId::parse(&text), expected, "{text}");
            }
            count += 1;
            assert_eq!(ServerId::from_id(id).unwrap().invite(), code);

            let characters: Vec<char> = code.replace('-', "")[CODE_TAG.len()..].chars().collect();
            for index in 0..characters.len() {
                let mut wrong = characters.clone();
                wrong[index] = if wrong[index] == 'A' { 'B' } else { 'A' };
                let wrong = format!("{CODE_TAG}{}", wrong.iter().collect::<String>());
                assert_eq!(ServerId::parse(&wrong), Err(InviteError::Typo));
            }
        }
        assert!(count > 1);
    }

    #[test]
    fn only_a_whole_id_is_read() {
        assert!(ServerId::from_id("abcdefgh2345").is_some());
        for text in [
            "",
            "abcdefgh234",
            "abcdefgh23456",
            "ABCDEFGH2345",
            "abcdefgh234 ",
            "abcdefgh2341",
            "äbcdefgh234",
        ] {
            assert_eq!(ServerId::from_id(text), None, "{text}");
        }
    }

    #[test]
    fn other_text_is_refused() {
        for (text, expected) in [
            ("", InviteError::NotAnInvite),
            ("NOPE-AAAA", InviteError::NotAnInvite),
            ("GLTN-", InviteError::WrongLength),
            ("GLTN-ABCD-EFGH-2345", InviteError::WrongLength),
            ("GLTN-ABCD-EFGH-2345-M-ABCD", InviteError::WrongLength),
            ("GLTN-1AAA-AAAA-AAAA-A", InviteError::Typo),
            ("GLTN-ÄAAA-AAAA-AAAA-A", InviteError::Typo),
        ] {
            assert_eq!(ServerId::parse(text), Err(expected), "{text}");
        }
    }
}
