#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Offset {
    x: f64,
    y: f64,
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_graph_drift(output: *mut Offset, count: usize, seconds: f64) {
    if output.is_null() || count == 0 || !seconds.is_finite() {
        return;
    }
    let offsets = unsafe { std::slice::from_raw_parts_mut(output, count) };
    let ramp = (seconds / 1.4).clamp(0.0, 1.0);
    let amplitude = 4.0 * ramp * ramp * (3.0 - 2.0 * ramp);
    for (index, offset) in offsets.iter_mut().enumerate() {
        let phase = index as f64 * 2.399_963;
        let pace = 0.38 + (index % 7) as f64 * 0.029;
        *offset = Offset {
            x: amplitude * (seconds * pace + phase).sin(),
            y: amplitude * 0.72 * (seconds * pace * 0.81 + phase * 1.61).cos(),
        };
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn foldwell_meter_sample(
    history: *mut f64,
    count: usize,
    peak: f64,
    prior: f64,
) -> f64 {
    if history.is_null() || count == 0 {
        return 0.0;
    }
    let history = unsafe { std::slice::from_raw_parts_mut(history, count) };
    let peak = if peak.is_finite() {
        peak.clamp(0.0, 1.0)
    } else {
        0.0
    };
    let gain = if peak > prior { 0.66 } else { 0.27 };
    let level = prior + (peak - prior) * gain;
    history.rotate_right(1);
    history[0] = ((level - 0.002).max(0.0) * 2.0).sqrt().min(1.0);
    if level < 0.0001 { 0.0 } else { level }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn drift_is_bounded_and_starts_at_rest() {
        let mut offsets = [Offset::default(); 8];
        unsafe { foldwell_graph_drift(offsets.as_mut_ptr(), offsets.len(), 0.0) };
        assert!(offsets.iter().all(|point| *point == Offset::default()));
        unsafe { foldwell_graph_drift(offsets.as_mut_ptr(), offsets.len(), 4.0) };
        assert!(offsets.iter().all(|point| point.x.abs() <= 4.0 && point.y.abs() <= 2.88));
        assert_ne!(offsets[0], offsets[1]);
    }

    #[test]
    fn meter_keeps_recent_peaks_and_decays_during_silence() {
        let mut levels = [0.0; 8];
        let peak = unsafe { foldwell_meter_sample(levels.as_mut_ptr(), levels.len(), 0.4, 0.0) };
        let displayed = levels[0];
        let quieter = unsafe { foldwell_meter_sample(levels.as_mut_ptr(), levels.len(), f64::NAN, peak) };
        assert!(quieter < peak && levels[0] < displayed);
        assert_eq!(levels[1], displayed);
        assert!(levels[2..].iter().all(|bar| *bar == 0.0));
    }
}
