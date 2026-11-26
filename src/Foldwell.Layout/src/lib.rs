mod ink;
mod motion;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Bounds {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

const MIN_COORDINATE: f64 = -100_000.0;
const MAX_COORDINATE: f64 = 100_000.0;
const MAX_SIZE: f64 = 10_000.0;
const SIDE_GUTTER: f64 = 14.0;
const TOP_GUTTER: f64 = 5.0;
const BOTTOM_GUTTER: f64 = 10.0;
const EDGE_LEFT: i32 = 1;
const EDGE_RIGHT: i32 = 2;
const EDGE_TOP: i32 = 4;
const EDGE_BOTTOM: i32 = 8;

fn axis(start: f64, length: f64, delta: f64, low: bool, high: bool, minimum: f64) -> (f64, f64) {
    if low && delta != 0.0 {
        let end = start + length;
        let position = (start + delta)
            .clamp(end - MAX_SIZE, end - minimum)
            .clamp(MIN_COORDINATE, MAX_COORDINATE);
        (position, end - position)
    } else if high {
        (start, (length + delta).clamp(minimum, MAX_SIZE))
    } else {
        (start, length)
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn foldwell_place(bounds: Bounds, dx: f64, dy: f64, edges: i32, min_width: f64, min_height: f64) -> Bounds {
    if edges == 0 {
        return Bounds {
            x: (bounds.x + dx).clamp(MIN_COORDINATE, MAX_COORDINATE),
            y: (bounds.y + dy).clamp(MIN_COORDINATE, MAX_COORDINATE),
            ..bounds
        };
    }
    let (x, width) = axis(bounds.x, bounds.width, dx, edges & EDGE_LEFT != 0, edges & EDGE_RIGHT != 0, min_width);
    let (y, height) = axis(bounds.y, bounds.height, dy, edges & EDGE_TOP != 0, edges & EDGE_BOTTOM != 0, min_height);
    Bounds { x, y, width, height }
}

#[unsafe(no_mangle)]
pub extern "C" fn foldwell_fit_image(bounds: Bounds, aspect: f64, border: f64) -> Bounds {
    if !aspect.is_finite() || aspect <= 0.0 {
        return bounds;
    }
    let inset = (2.0 * border).clamp(0.0, bounds.width.min(bounds.height) - 1.0);
    let width = ((bounds.height - inset) * aspect + inset).clamp(1.0, bounds.width);
    let height = ((bounds.width - inset) / aspect + inset).clamp(1.0, bounds.height);
    Bounds {
        x: bounds.x + (bounds.width - width) / 2.0,
        y: bounds.y + (bounds.height - height) / 2.0,
        width,
        height,
    }
}

fn side_exclusion(card: Bounds, line_width: f64, minimum_column: f64) -> Bounds {
    let left_space = (card.x - SIDE_GUTTER).max(0.0);
    let right_space = (line_width - card.x - card.width - SIDE_GUTTER).max(0.0);
    // Keep a single reading column alongside a group. Near the center, prefer
    // the leading column to avoid a large change for nearly identical placements.
    let (x, width) = if left_space.max(right_space) < minimum_column {
        (0.0, line_width)
    } else if left_space >= minimum_column && left_space + SIDE_GUTTER >= right_space {
        (left_space, line_width - left_space)
    } else {
        (0.0, line_width - right_space)
    };
    Bounds { x, width, ..card }
}

fn wrap_bands(cards: &mut [Bounds], line_width: f64, minimum_column: f64, line_height: f64) -> usize {
    if !line_width.is_finite() || line_width <= 0.0 {
        return 0;
    }
    let mut count = 0;
    for index in 0..cards.len() {
        let card = cards[index];
        if ![card.x, card.y, card.width, card.height].into_iter().all(f64::is_finite)
            || card.width <= 0.0 || card.height <= 0.0 {
            continue;
        }
        let left = card.x.max(0.0);
        let right = (card.x + card.width).min(line_width);
        let bottom = card.y + card.height;
        if right <= left || bottom <= 0.0 {
            continue;
        }
        let top = (card.y - TOP_GUTTER).max(0.0);
        cards[count] = Bounds { x: left, y: top, width: right - left, height: bottom + BOTTOM_GUTTER - top };
        count += 1;
    }
    if count == 0 {
        return 0;
    }
    cards[..count].sort_unstable_by(|a, b| a.y.total_cmp(&b.y).then(a.x.total_cmp(&b.x)));
    let mut region = cards[0];
    let mut written = 0;
    for index in 1..count {
        let next = cards[index];
        let bottom = region.y + region.height;
        if next.y - bottom >= line_height {
            cards[written] = side_exclusion(region, line_width, minimum_column);
            written += 1;
            region = next;
        } else {
            let left = region.x.min(next.x);
            let right = (region.x + region.width).max(next.x + next.width);
            region.x = left;
            region.width = right - left;
            region.height = bottom.max(next.y + next.height) - region.y;
        }
    }
    cards[written] = side_exclusion(region, line_width, minimum_column);
    written + 1
}

/// Replaces the beginning of the rectangle buffer with the ordered wrap bands.
///
/// # Safety
/// For a nonzero count, the buffer must be writable and contain that many initialized rectangles.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_wrap_bands(
    bounds: *mut Bounds,
    count: usize,
    line_width: f64,
    minimum_column: f64,
    line_height: f64,
) -> usize {
    if count == 0 {
        return 0;
    }
    let cards = unsafe { std::slice::from_raw_parts_mut(bounds, count) };
    wrap_bands(cards, line_width, minimum_column, line_height)
}

#[repr(C)]
#[derive(Debug, PartialEq)]
pub struct TextEdit {
    start: usize,
    removed: usize,
    inserted: usize,
}

fn inside_surrogate_pair(text: &[u16], index: usize) -> bool {
    index > 0 && index < text.len()
        && (0xD800..=0xDBFF).contains(&text[index - 1])
        && (0xDC00..=0xDFFF).contains(&text[index])
}

fn text_edit(before: &[u16], after: &[u16]) -> TextEdit {
    let start = before.iter().zip(after).take_while(|(a, b)| a == b).count();
    let suffix = before[start..].iter().rev().zip(after[start..].iter().rev())
        .take_while(|(a, b)| a == b).count();
    let mut old_end = before.len() - suffix;
    let mut new_end = after.len() - suffix;
    if inside_surrogate_pair(before, old_end) || inside_surrogate_pair(after, new_end) {
        old_end += 1;
        new_end += 1;
    }
    let start = if inside_surrogate_pair(before, start) || inside_surrogate_pair(after, start) {
        start - 1
    } else {
        start
    };
    TextEdit { start, removed: old_end - start, inserted: new_end - start }
}

/// Finds the one changed span using the editor's UTF-16 offsets.
///
/// # Safety
/// Each nonempty input must be valid for reads of the supplied number of UTF-16 units.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_text_edit(
    before: *const u16, before_len: usize, after: *const u16, after_len: usize,
) -> TextEdit {
    let before = if before_len == 0 { &[] } else { unsafe { std::slice::from_raw_parts(before, before_len) } };
    let after = if after_len == 0 { &[] } else { unsafe { std::slice::from_raw_parts(after, after_len) } };
    text_edit(before, after)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn placement_retains_fractional_positions_and_opposite_resize_edge() {
        let original = Bounds { x: -3.125, y: 18.75, width: 181.0, height: 125.0 };
        let moved = foldwell_place(original, 17.2, -25.5, 0, 40.0, 40.0);
        assert_eq!((moved.x, moved.y), (14.075, -6.75));
        let resized = foldwell_place(original, 200.0, 0.0, EDGE_LEFT, 40.0, 40.0);
        assert_eq!(resized.width, 40.0);
        assert_eq!(resized.x + resized.width, original.x + original.width);
    }

    #[test]
    fn resizing_uses_the_visible_photo_and_anchors_the_opposite_edge() {
        let frame = Bounds { x: 120.25, y: 9.0, width: 360.0, height: 280.0 };
        let photo = foldwell_fit_image(frame, 1.5, 0.0);
        assert_eq!(photo, Bounds { y: 29.0, height: 240.0, ..frame });
        let right = foldwell_place(photo, -80.5, 32.0, EDGE_RIGHT, 32.0, 32.0);
        assert_eq!(right, Bounds { width: 279.5, ..photo });
        let left = foldwell_place(right, 45.5, -400.0, EDGE_LEFT, 32.0, 32.0);
        assert_eq!(left.x + left.width, right.x + right.width);
        assert_eq!((left.y, left.height), (right.y, right.height));
        let top = foldwell_place(left, 40.0, 10.0, EDGE_TOP, 32.0, 32.0);
        assert_eq!((top.x, top.width), (left.x, left.width));
        assert_eq!(top.y + top.height, left.y + left.height);
        let bottom = foldwell_place(top, 50.0, -600.0, EDGE_BOTTOM, 32.0, 32.0);
        assert_eq!(bottom, Bounds { height: 32.0, ..top });
    }

    #[test]
    fn a_fitted_photo_preserves_its_aspect_inside_a_border() {
        let frame = Bounds { x: 0.0, y: 0.0, width: 200.0, height: 170.0 };
        let photo = foldwell_fit_image(frame, 2.0, 2.0);
        assert_eq!(photo, Bounds { y: 34.0, height: 102.0, ..frame });
        assert_eq!((photo.width - 4.0) / (photo.height - 4.0), 2.0);
    }

    #[test]
    fn wrap_bands_ignore_off_page_cards_and_keep_gaps_and_reading_order() {
        let left = Bounds { x: 5.0, y: 80.0, width: 180.0, height: 100.0 };
        let right = Bounds { x: 410.0, y: 230.0, ..left };
        let off_page = Bounds { x: -400.0, y: 160.0, ..left };
        let mut items = [right, off_page, left];
        assert_eq!(wrap_bands(&mut items, 600.0, 130.0, 24.0), 2);
        assert_eq!(items[0], Bounds { x: 0.0, y: 75.0, width: 199.0, height: 115.0 });
        assert_eq!(items[1], Bounds { x: 396.0, y: 225.0, width: 204.0, height: 115.0 });
    }

    #[test]
    fn overlapping_cards_offer_one_reading_column_or_full_width_below() {
        let top = Bounds { x: 8.0, y: 80.0, width: 170.0, height: 110.0 };
        let lower = Bounds { x: 35.0, y: 169.0, ..top };
        let mut same_side = [lower, top];
        assert_eq!(wrap_bands(&mut same_side, 600.0, 130.0, 24.0), 1);
        assert_eq!(same_side[0], Bounds { x: 0.0, y: 75.0, width: 219.0, height: 214.0 });
        let mut opposite_sides = [Bounds { x: 390.0, ..lower }, top];
        assert_eq!(wrap_bands(&mut opposite_sides, 600.0, 130.0, 24.0), 1);
        assert_eq!(opposite_sides[0].width, 600.0);
    }

    #[test]
    fn centered_card_uses_a_predictable_side() {
        let mut left_of_center = [Bounds { x: 199.0, y: 10.0, width: 200.0, height: 100.0 }];
        let mut right_of_center = [Bounds { x: 201.0, ..left_of_center[0] }];
        for cards in [&mut left_of_center, &mut right_of_center] {
            assert_eq!(wrap_bands(cards, 600.0, 130.0, 24.0), 1);
            assert!(cards[0].x > 0.0);
        }
    }

    #[test]
    fn edit_ranges_respect_utf16_surrogate_pairs_and_empty_text() {
        let before: Vec<_> = "A🦊\r\nB".encode_utf16().collect();
        let after: Vec<_> = "A🦉\r\nB".encode_utf16().collect();
        assert_eq!(text_edit(&before, &after), TextEdit { start: 1, removed: 2, inserted: 2 });
        assert_eq!(text_edit(&[], &after), TextEdit { start: 0, removed: 0, inserted: after.len() });
        let other_high = [b'A' as u16, 0xD83D, before[2], 13, 10, b'B' as u16];
        assert_eq!(text_edit(&before, &other_high), TextEdit { start: 1, removed: 2, inserted: 2 });
        assert_eq!(text_edit(&before, &before), TextEdit { start: before.len(), removed: 0, inserted: 0 });
    }
}
