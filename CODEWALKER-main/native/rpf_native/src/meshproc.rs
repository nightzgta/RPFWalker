use std::slice;

#[no_mangle]
pub unsafe extern "C" fn rpf_native_compute_smooth_normals(
    pos_ptr: *const f32,
    vert_count: u32,
    idx_ptr: *const u32,
    idx_count: u32,
    out_norm_ptr: *mut f32,
) -> i32 {
    if pos_ptr.is_null() || out_norm_ptr.is_null() {
        return 1;
    }
    let vc = vert_count as usize;
    let out = slice::from_raw_parts_mut(out_norm_ptr, vc * 3);
    out.fill(0.0);
    if vc == 0 {
        return 0;
    }

    let pos = slice::from_raw_parts(pos_ptr, vc * 3);
    if !idx_ptr.is_null() && idx_count >= 3 {
        let ic = idx_count as usize;
        let idx = slice::from_raw_parts(idx_ptr, ic);
        let mut t = 0usize;
        while t + 2 < ic {
            let i0 = idx[t] as usize;
            let i1 = idx[t + 1] as usize;
            let i2 = idx[t + 2] as usize;
            t += 3;
            if i0 >= vc || i1 >= vc || i2 >= vc {
                continue;
            }
            let p0 = i0 * 3;
            let p1 = i1 * 3;
            let p2 = i2 * 3;

            let ax = pos[p1] - pos[p0];
            let ay = pos[p1 + 1] - pos[p0 + 1];
            let az = pos[p1 + 2] - pos[p0 + 2];

            let bx = pos[p2] - pos[p0];
            let by = pos[p2 + 1] - pos[p0 + 1];
            let bz = pos[p2 + 2] - pos[p0 + 2];

            let fx = ay * bz - az * by;
            let fy = az * bx - ax * bz;
            let fz = ax * by - ay * bx;
            let len_sq = fx * fx + fy * fy + fz * fz;
            if len_sq <= 1e-12f32 {
                continue;
            }

            out[p0] += fx;
            out[p0 + 1] += fy;
            out[p0 + 2] += fz;
            out[p1] += fx;
            out[p1 + 1] += fy;
            out[p1 + 2] += fz;
            out[p2] += fx;
            out[p2 + 1] += fy;
            out[p2 + 2] += fz;
        }
    }

    for i in 0..vc {
        let base = i * 3;
        let nx = out[base];
        let ny = out[base + 1];
        let nz = out[base + 2];
        let len_sq = nx * nx + ny * ny + nz * nz;
        if len_sq > 1e-8f32 {
            let inv = 1.0f32 / len_sq.sqrt();
            out[base] = nx * inv;
            out[base + 1] = ny * inv;
            out[base + 2] = nz * inv;
        } else {
            out[base] = 0.0;
            out[base + 1] = 1.0;
            out[base + 2] = 0.0;
        }
    }
    0
}

#[no_mangle]
pub unsafe extern "C" fn rpf_native_pack_vertices_and_bounds(
    pos_ptr: *const f32,
    norm_ptr: *const f32,
    norm_count: u32,
    uv_ptr: *const f32,
    uv_count: u32,
    vert_count: u32,
    out_interleaved_ptr: *mut f32,
    out_min_ptr: *mut f32,
    out_max_ptr: *mut f32,
) -> i32 {
    if pos_ptr.is_null() || out_interleaved_ptr.is_null() || out_min_ptr.is_null() || out_max_ptr.is_null() {
        return 1;
    }
    let vc = vert_count as usize;
    let out_min = slice::from_raw_parts_mut(out_min_ptr, 3);
    let out_max = slice::from_raw_parts_mut(out_max_ptr, 3);
    if vc == 0 {
        out_min.fill(0.0);
        out_max.fill(0.0);
        return 0;
    }

    let pos = slice::from_raw_parts(pos_ptr, vc * 3);
    let nc = norm_count as usize;
    let uc = uv_count as usize;
    let norms = if !norm_ptr.is_null() && nc > 0 { Some(slice::from_raw_parts(norm_ptr, nc * 3)) } else { None };
    let uvs = if !uv_ptr.is_null() && uc > 0 { Some(slice::from_raw_parts(uv_ptr, uc * 2)) } else { None };
    let out = slice::from_raw_parts_mut(out_interleaved_ptr, vc * 8);

    let mut min_x = f32::MAX;
    let mut min_y = f32::MAX;
    let mut min_z = f32::MAX;
    let mut max_x = f32::MIN;
    let mut max_y = f32::MIN;
    let mut max_z = f32::MIN;

    for i in 0..vc {
        let pi = i * 3;
        let px = pos[pi];
        let py = pos[pi + 1];
        let pz = pos[pi + 2];

        if px < min_x { min_x = px; }
        if py < min_y { min_y = py; }
        if pz < min_z { min_z = pz; }
        if px > max_x { max_x = px; }
        if py > max_y { max_y = py; }
        if pz > max_z { max_z = pz; }

        let (nx, ny, nz) = match norms {
            Some(ns) if i < nc => {
                let x = ns[pi];
                let y = ns[pi + 1];
                let z = ns[pi + 2];
                let len_sq = x * x + y * y + z * z;
                if len_sq > 0.0001f32 {
                    let inv = 1.0f32 / len_sq.sqrt();
                    (x * inv, y * inv, z * inv)
                } else {
                    (0.0, 0.0, 1.0)
                }
            }
            _ => (0.0, 0.0, 1.0),
        };

        let (u, v) = match uvs {
            Some(us) if i < uc => (us[i * 2], 1.0f32 - us[i * 2 + 1]),
            _ => (0.0, 1.0),
        };

        let oi = i * 8;
        out[oi] = px;
        out[oi + 1] = py;
        out[oi + 2] = pz;
        out[oi + 3] = nx;
        out[oi + 4] = ny;
        out[oi + 5] = nz;
        out[oi + 6] = u;
        out[oi + 7] = v;
    }

    out_min[0] = min_x;
    out_min[1] = min_y;
    out_min[2] = min_z;
    out_max[0] = max_x;
    out_max[1] = max_y;
    out_max[2] = max_z;
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn smooth_normals_and_bounds_work() {
        let pos: [f32; 9] = [0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0];
        let idx: [u32; 3] = [0, 1, 2];
        let mut norms = [0.0f32; 9];
        unsafe {
            assert_eq!(rpf_native_compute_smooth_normals(pos.as_ptr(), 3, idx.as_ptr(), 3, norms.as_mut_ptr()), 0);
        }
        assert!((norms[2] - 1.0).abs() < 1e-5);

        let uvs: [f32; 6] = [0.25, 0.75, 0.5, 0.25, 0.0, 1.0];
        let mut packed = [0.0f32; 24];
        let mut min = [0.0f32; 3];
        let mut max = [0.0f32; 3];
        unsafe {
            assert_eq!(
                rpf_native_pack_vertices_and_bounds(
                    pos.as_ptr(),
                    norms.as_ptr(),
                    3,
                    uvs.as_ptr(),
                    3,
                    3,
                    packed.as_mut_ptr(),
                    min.as_mut_ptr(),
                    max.as_mut_ptr(),
                ),
                0
            );
        }
        assert_eq!(min, [0.0, 0.0, 0.0]);
        assert_eq!(max, [1.0, 1.0, 0.0]);
        assert!((packed[7] - 0.25).abs() < 1e-6); // 1 - 0.75
    }
}
