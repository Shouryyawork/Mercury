use core::slice;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct InkPoint {
    x: f32,
    y: f32,
    pressure: f32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct InkVertex {
    x: f32,
    y: f32,
}

impl InkVertex {
    fn mix(self, other: Self, t: f32) -> Self {
        Self { x: self.x + (other.x - self.x) * t, y: self.y + (other.y - self.y) * t }
    }

    fn distance_squared(self, other: Self) -> f32 {
        (self.x - other.x).powi(2) + (self.y - other.y).powi(2)
    }
}

impl InkPoint {
    fn position(self) -> InkVertex {
        InkVertex { x: self.x, y: self.y }
    }

    fn mix(self, other: Self, t: f32) -> Self {
        let position = self.position().mix(other.position(), t);
        Self { x: position.x, y: position.y, pressure: self.pressure + (other.pressure - self.pressure) * t }
    }
}

/// # Safety
/// The non-null output must point to one writable InkPoint.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_ink_sample(
    mut point: InkPoint, previous: InkPoint, has_previous: u32,
    left: f32, top: f32, right: f32, bottom: f32, output: *mut InkPoint,
) -> u32 {
    if !point.x.is_finite() || !point.y.is_finite() || right < left || bottom < top {
        return 0;
    }
    point.x = point.x.clamp(left, right);
    point.y = point.y.clamp(top, bottom);
    point.pressure = if point.pressure.is_finite() { point.pressure.clamp(0.0, 1.0) } else { 0.5 };
    if has_previous != 0 && point.position().distance_squared(previous.position()) < 0.16 {
        return 0;
    }
    unsafe { output.write(point) };
    1
}

const CURVE_STEPS: usize = 3;
const CAP_STEPS: usize = 8;

fn smooth_count(count: usize) -> usize {
    (count - 1) * CURVE_STEPS + 1
}

fn sample(points: &[InkPoint], index: usize) -> InkPoint {
    let segment = index / CURVE_STEPS;
    let t = (index % CURVE_STEPS) as f32 / CURVE_STEPS as f32;
    let a = points[segment];
    if segment == points.len() - 1 {
        return a;
    }
    let b = points[segment + 1];
    let before = if segment == 0 { a } else { points[segment - 1].mix(a, 0.5) };
    let middle = a.mix(b, 0.5);
    let after = if segment + 2 == points.len() { b } else { b.mix(points[segment + 2], 0.5) };
    // A cubic with handles at each side of the raw segment softens corners
    // while leaving the first and last positions under the pointer.
    let p = a.mix(middle.mix(before, 0.3), 0.4);
    let q = b.mix(middle.mix(after, 0.3), 0.4);
    a.mix(p, t).mix(p.mix(q, t), t).mix(p.mix(q, t).mix(q.mix(b, t), t), t)
}

fn radius(point: InkPoint, width: f32, tool: u32) -> f32 {
    let scale = match tool {
        0 => 0.55 + point.pressure * 0.9,
        1 => 0.4 + point.pressure * 1.2,
        _ => 1.0,
    };
    width * scale * 0.5
}

fn outline(points: &[InkPoint], width: f32, tool: u32, output: &mut [InkVertex]) -> usize {
    if points.is_empty() {
        return 0;
    }
    let count = smooth_count(points.len());
    let needed = if count == 1 { CAP_STEPS * 2 } else { count * 2 + (CAP_STEPS - 1) * 2 };
    if needed > output.len() {
        return 0;
    }
    let arc = |point: InkPoint, angle: f32| {
        let (sin, cos) = angle.sin_cos();
        let r = radius(point, width, tool);
        InkVertex { x: point.x + cos * r, y: point.y + sin * r }
    };
    if count == 1 {
        for (index, vertex) in output[..needed].iter_mut().enumerate() {
            *vertex = arc(points[0], index as f32 * core::f32::consts::TAU / needed as f32);
        }
        return needed;
    }
    let right_end = count + CAP_STEPS - 1;
    let mut previous = points[0];
    let mut current = points[0];
    for index in 0..count {
        let next = sample(points, (index + 1).min(count - 1));
        let dx = next.x - previous.x;
        let dy = next.y - previous.y;
        let normal = dy.atan2(dx) + core::f32::consts::FRAC_PI_2;
        output[index] = arc(current, normal);
        output[right_end + count - index - 1] = arc(current, normal + core::f32::consts::PI);
        if index == 0 || index == count - 1 {
            let end = index != 0;
            let start = if end { count } else { right_end + count };
            let angle = if end { normal } else { normal + core::f32::consts::PI };
            for step in 1..CAP_STEPS {
                output[start + step - 1] = arc(current, angle - step as f32 * core::f32::consts::PI / CAP_STEPS as f32);
            }
        }
        previous = current;
        current = next;
    }
    needed
}

/// # Safety
/// Nonempty input and output ranges must be valid, initialized where read, and disjoint.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_ink_outline(
    points: *const InkPoint, count: usize, width: f32, tool: u32,
    output: *mut InkVertex, capacity: usize,
) -> usize {
    if count == 0 || capacity == 0 {
        return 0;
    }
    outline(unsafe { slice::from_raw_parts(points, count) }, width, tool,
        unsafe { slice::from_raw_parts_mut(output, capacity) })
}

fn point_to_segment(point: InkVertex, a: InkVertex, b: InkVertex) -> f32 {
    let dx = b.x - a.x;
    let dy = b.y - a.y;
    let length = dx * dx + dy * dy;
    if length == 0.0 {
        return point.distance_squared(a);
    }
    let t = (((point.x - a.x) * dx + (point.y - a.y) * dy) / length).clamp(0.0, 1.0);
    point.distance_squared(a.mix(b, t))
}

fn intersects(a: InkVertex, b: InkVertex, c: InkVertex, d: InkVertex) -> bool {
    let cross = |p: InkVertex, q: InkVertex, r: InkVertex|
        (q.x - p.x) * (r.y - p.y) - (q.y - p.y) * (r.x - p.x);
    cross(a, b, c) * cross(a, b, d) < 0.0 && cross(c, d, a) * cross(c, d, b) < 0.0
}

/// # Safety
/// The nonempty points range must be valid for the supplied number of points.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_ink_hit(
    points: *const InkPoint, count: usize, width: f32, tool: u32,
    from: InkVertex, to: InkVertex, eraser: f32,
) -> u32 {
    if count == 0 {
        return 0;
    }
    let points = unsafe { slice::from_raw_parts(points, count) };
    let mut prior = points[0];
    for index in 0..smooth_count(count) {
        let next = sample(points, index);
        let reach = eraser + radius(prior, width, tool).max(radius(next, width, tool));
        let threshold = reach * reach;
        let a = prior.position();
        let b = next.position();
        if point_to_segment(a, from, to) <= threshold || point_to_segment(b, from, to) <= threshold
            || point_to_segment(from, a, b) <= threshold || point_to_segment(to, a, b) <= threshold
            || intersects(a, b, from, to)
        {
            return 1;
        }
        prior = next;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn creates_a_round_cap_and_responds_to_pressure() {
        let mut vertices = [InkVertex::default(); 64];
        let center = InkPoint { x: 20.0, y: 20.0, pressure: 0.25 };
        assert_eq!(outline(&[center], 10.0, 0, &mut vertices), 16);
        let first = vertices[0].x;
        let pressure = InkPoint { pressure: 0.9, ..center };
        assert_eq!(outline(&[pressure], 10.0, 0, &mut vertices), 16);
        assert!(vertices[0].x > first);
        let end = InkPoint { x: 42.0, y: 55.0, ..center };
        assert_eq!(outline(&[center, end], 10.0, 1, &mut vertices), 22);
    }

    #[test]
    fn clip_and_swept_eraser_follow_the_page() {
        let mut output = InkPoint::default();
        let input = InkPoint { x: 105.0, y: -8.0, pressure: 2.0 };
        assert_eq!(unsafe { foldwell_ink_sample(input, output, 0, 0.0, 0.0, 100.0, 120.0, &mut output) }, 1);
        assert_eq!((output.x, output.y, output.pressure), (100.0, 0.0, 1.0));
        assert_eq!(unsafe { foldwell_ink_sample(input, output, 1, 0.0, 0.0, 100.0, 120.0, &mut output) }, 0);
        let points = [InkPoint { x: 10.0, y: 20.0, pressure: 0.5 }, InkPoint { x: 70.0, y: 20.0, pressure: 0.5 }];
        let start = InkVertex { x: 35.0, y: 0.0 };
        let stop = InkVertex { x: 35.0, y: 50.0 };
        assert_eq!(unsafe { foldwell_ink_hit(points.as_ptr(), points.len(), 4.0, 0, start, stop, 4.0) }, 1);
        assert_eq!(unsafe { foldwell_ink_hit(points.as_ptr(), points.len(), 4.0, 0, InkVertex { x: 80.0, y: 0.0 }, InkVertex { x: 80.0, y: 50.0 }, 4.0) }, 0);
    }
}
