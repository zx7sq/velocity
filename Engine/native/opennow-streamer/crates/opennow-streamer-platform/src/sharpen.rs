// Two original scanlines suffice for an in-place RGB24 pass. No temporal history.
#[derive(Default)]
pub(crate) struct Filter {
    above: Vec<u8>,
    row: Vec<u8>,
}

impl Filter {
    pub(crate) fn apply(&mut self, rgb: &mut [u8], width: usize) {
        let pitch = width * 3;
        if width < 3 || rgb.len() < 3 * pitch {
            return;
        }
        self.above.resize(pitch, 0);
        self.row.resize(pitch, 0);
        self.above.copy_from_slice(&rgb[..pitch]);
        for y in 1..rgb.len() / pitch - 1 {
            let (head, tail) = rgb.split_at_mut((y + 1) * pitch);
            let dst = &mut head[y * pitch..];
            self.row.copy_from_slice(dst);
            sharpen_row(dst, &self.above, &self.row, &tail[..pitch]);
            std::mem::swap(&mut self.above, &mut self.row);
        }
    }
}

fn sharpen_row(dst: &mut [u8], up: &[u8], row: &[u8], down: &[u8]) {
    let n = dst.len();
    assert!(up.len() == n && row.len() == n && down.len() == n);
    for i in 3..n - 3 {
        let c = row[i] as i16;
        let sum = up[i] as i16 + down[i] as i16 + row[i - 3] as i16 + row[i + 3] as i16;
        // Add half the high-frequency detail, limiting halos on high contrast HUD edges.
        let detail = ((4 * c - sum) / 8).clamp(-10, 10);
        dst[i] = (c + detail).clamp(0, 255) as u8;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn velocity_sharpen() {
        let mut f = Filter::default();
        let mut rgb = vec![100; 5 * 5 * 3];
        rgb[36..39].copy_from_slice(&[255, 0, 140]);
        f.apply(&mut rgb, 5);
        assert_eq!(&rgb[36..39], &[255, 0, 150]);
        for i in [21, 33, 39, 51] {
            assert_eq!(&rgb[i..i + 3], &[90, 110, 95]);
        }
        assert_eq!(&rgb[..15], &[100; 15]);
        let mut flat = vec![64; 6 * 4 * 3];
        f.apply(&mut flat, 6);
        assert_eq!(flat, vec![64; 6 * 4 * 3]);
    }

    #[test]
    #[ignore]
    fn velocity_sharpen_cost() {
        for w in [1280, 1920] {
            let mut f = Filter::default();
            let mut rgb: Vec<_> = (0..w * w * 9 / 16 * 3).map(|i| (i * 37) as u8).collect();
            f.apply(&mut rgb, w);
            let start = std::time::Instant::now();
            for _ in 0..120 {
                f.apply(std::hint::black_box(&mut rgb), w);
            }
            println!(
                "{w} wide: {:.3} ms/frame",
                start.elapsed().as_secs_f64() * 1000. / 120.
            );
        }
    }
}
