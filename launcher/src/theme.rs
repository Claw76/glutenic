//! Deadlock-inspired warm dark palette with brass accents.

use rune::Color;
use rune::color::hex;

/// Colours used by the launcher window.
#[derive(Debug, Clone, Copy)]
pub struct Palette {
    pub bg_top: Color,
    pub bg_bottom: Color,
    pub glow: Color,
    pub field: Color,
    pub border: Color,
    pub border_strong: Color,
    pub hairline: Color,
    pub text: Color,
    pub muted: Color,
    pub muted_dim: Color,
    pub accent: Color,
    pub accent_hover: Color,
    pub accent_press: Color,
    pub accent_ink: Color,
    pub warn: Color,
    pub danger: Color,
    pub success: Color,
    pub hover: Color,
    pub press: Color,
    pub focus: Color,
}

fn color(code: &str) -> Color {
    hex(code).unwrap_or(Color::BLACK)
}

#[must_use]
pub fn palette() -> Palette {
    let accent = color("#d2a04a");
    Palette {
        bg_top: color("#191511"),
        bg_bottom: color("#110f0c"),
        glow: accent.alpha(0.06),
        field: color("#14110e"),
        border: color("#332b22"),
        border_strong: color("#463b2d"),
        hairline: color("#272019"),
        text: color("#f1e8d7"),
        muted: color("#a39783"),
        muted_dim: color("#8c816e"),
        accent,
        accent_hover: color("#dfb15e"),
        accent_press: color("#b98b3d"),
        accent_ink: color("#1b1409"),
        warn: color("#e2a24c"),
        danger: color("#e27866"),
        success: color("#a8b97e"),
        hover: color("#211b15"),
        press: color("#2a221a"),
        focus: color("#d2a04a").alpha(0.38),
    }
}
