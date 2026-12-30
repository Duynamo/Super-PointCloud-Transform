use anyhow::{Context, Result};
use clap::{Parser, Subcommand};
use e57::{E57Reader, E57Writer, IndexBounds, PointCloud, Quaternion, RecordDataType, RecordName, RecordValue, Translation};
use las::{Builder, Reader, Writer};
use serde::Serialize;
use std::collections::HashSet;
use std::io::Write;
use std::path::{Path, PathBuf};

fn emit_progress(pct: u64) {
    println!("PROGRESS:{}", pct);
    let _ = std::io::stdout().flush();
}

#[derive(Parser)]
#[command(name = "pc_transform_cli", about = "Inspect and bake 4x4 transforms into LAS/E57 point clouds")]
struct Cli {
    #[command(subcommand)]
    command: Commands,
}

#[derive(Subcommand)]
enum Commands {
    /// Inspect header/metadata and origin/pose of a LAS or E57 file
    Inspect {
        #[arg(short, long)]
        input: PathBuf,
    },
    /// Bake a 4x4 row-major transform matrix (in meters) into a LAS or E57 file
    Bake {
        #[arg(short, long)]
        input: PathBuf,
        #[arg(short, long)]
        output: PathBuf,
        /// 16 comma-separated floats (row-major 4x4 matrix)
        #[arg(short, long)]
        matrix: String,
    },
}

#[derive(Serialize)]
struct ScanInfo {
    name: String,
    point_count: u64,
    translation: [f64; 3],
    matrix: [f64; 16],
}

#[derive(Serialize)]
struct InspectResult {
    format: String,
    point_count: u64,
    offset: [f64; 3],
    scale: [f64; 3],
    bounds_min: [f64; 3],
    bounds_max: [f64; 3],
    matrix: [f64; 16],
    scans: Vec<ScanInfo>,
}

fn identity_matrix() -> [f64; 16] {
    [
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]
}

fn quat_translation_to_matrix(q: &Quaternion, t: &Translation) -> [f64; 16] {
    let (w, x, y, z) = (q.w, q.x, q.y, q.z);
    let r00 = 1.0 - 2.0 * (y * y + z * z);
    let r01 = 2.0 * (x * y - w * z);
    let r02 = 2.0 * (x * z + w * y);

    let r10 = 2.0 * (x * y + w * z);
    let r11 = 1.0 - 2.0 * (x * x + z * z);
    let r12 = 2.0 * (y * z - w * x);

    let r20 = 2.0 * (x * z - w * y);
    let r21 = 2.0 * (y * z + w * x);
    let r22 = 1.0 - 2.0 * (x * x + y * y);

    [
        r00, r01, r02, t.x,
        r10, r11, r12, t.y,
        r20, r21, r22, t.z,
        0.0, 0.0, 0.0, 1.0,
    ]
}

fn mul_mat4(a: &[f64; 16], b: &[f64; 16]) -> [f64; 16] {
    let mut out = [0.0; 16];
    for r in 0..4 {
        for c in 0..4 {
            out[r * 4 + c] =
                a[r * 4] * b[c] +
                a[r * 4 + 1] * b[4 + c] +
                a[r * 4 + 2] * b[8 + c] +
                a[r * 4 + 3] * b[12 + c];
        }
    }
    out
}

fn transform_point(m: &[f64; 16], x: f64, y: f64, z: f64) -> (f64, f64, f64) {
    let nx = m[0] * x + m[1] * y + m[2] * z + m[3];
    let ny = m[4] * x + m[5] * y + m[6] * z + m[7];
    let nz = m[8] * x + m[9] * y + m[10] * z + m[11];
    (nx, ny, nz)
}

fn transform_normal(m: &[f64; 16], nx: f64, ny: f64, nz: f64) -> (f64, f64, f64) {
    let rx = m[0] * nx + m[1] * ny + m[2] * nz;
    let ry = m[4] * nx + m[5] * ny + m[6] * nz;
    let rz = m[8] * nx + m[9] * ny + m[10] * nz;
    let len = (rx * rx + ry * ry + rz * rz).sqrt();
    if len > 1e-12 {
        (rx / len, ry / len, rz / len)
    } else {
        (rx, ry, rz)
    }
}

fn ensure_different_paths(input: &Path, output: &Path) -> Result<()> {
    if let (Ok(in_abs), Ok(out_abs)) = (std::fs::canonicalize(input), std::fs::canonicalize(output)) {
        if in_abs == out_abs {
            anyhow::bail!("Input and output paths must be different to avoid overwriting the source file");
        }
    }
    Ok(())
}

fn normalize_index_bounds(pc: &PointCloud) -> Option<IndexBounds> {
    let has_row = pc.prototype.iter().any(|r| r.name == RecordName::RowIndex);
    let has_col = pc.prototype.iter().any(|r| r.name == RecordName::ColumnIndex);
    let mut bounds = pc.index_bounds.clone()?;
    // CloudCompare allocates ScanGrid using (max - min + 1) but indexes directly by raw row/column.
    // Keeping row_min = 0 and column_min = 0 prevents out-of-bounds crashes when leading rows are empty.
    if has_row || bounds.row_max.is_some() {
        bounds.row_min = Some(0);
    }
    if has_col || bounds.column_max.is_some() {
        bounds.column_min = Some(0);
    }
    Some(bounds)
}

fn unique_scan_guid(pc: &PointCloud, idx: usize, used: &mut HashSet<String>) -> String {
    if let Some(g) = &pc.guid {
        if !g.is_empty() && used.insert(g.clone()) {
            return g.clone();
        }
    }
    let mut candidate = format!("Scan_{}", idx + 1);
    let mut suffix = 1usize;
    while !used.insert(candidate.clone()) {
        suffix += 1;
        candidate = format!("Scan_{}_{}", idx + 1, suffix);
    }
    candidate
}

fn find_unknown_record(prototype: &[e57::Record], ns: &str, name: &str) -> Option<usize> {
    prototype.iter().position(|r| match &r.name {
        RecordName::Unknown { namespace, name: n } => namespace == ns && n == name,
        _ => false,
    })
}

fn record_value_from_f64(dt: &RecordDataType, val: f64) -> Result<RecordValue> {
    match dt {
        RecordDataType::Single { .. } => Ok(RecordValue::Single(val as f32)),
        RecordDataType::Double { .. } => Ok(RecordValue::Double(val)),
        _ => anyhow::bail!("Expected float record type for normal component"),
    }
}

fn parse_matrix(s: &str) -> Result<[f64; 16]> {
    let vals: Vec<f64> = s
        .split(',')
        .map(|v| v.trim().parse::<f64>())
        .collect::<std::result::Result<Vec<_>, _>>()
        .context("Failed to parse 4x4 matrix floats")?;
    if vals.len() != 16 {
        anyhow::bail!("Expected 16 floats for 4x4 matrix, got {}", vals.len());
    }
    let mut arr = [0.0; 16];
    arr.copy_from_slice(&vals);
    Ok(arr)
}

fn inspect_file(path: &Path) -> Result<InspectResult> {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_lowercase();

    match ext.as_str() {
        "las" | "laz" => {
            let reader = Reader::from_path(path).context("Failed to open LAS/LAZ file")?;
            let h = reader.header();
            let t = h.transforms();
            let b = h.bounds();
            let offset = [t.x.offset, t.y.offset, t.z.offset];
            let mut mat = identity_matrix();
            mat[3] = offset[0];
            mat[7] = offset[1];
            mat[11] = offset[2];

            Ok(InspectResult {
                format: ext.to_uppercase(),
                point_count: h.number_of_points(),
                offset,
                scale: [t.x.scale, t.y.scale, t.z.scale],
                bounds_min: [b.min.x, b.min.y, b.min.z],
                bounds_max: [b.max.x, b.max.y, b.max.z],
                matrix: mat,
                scans: vec![],
            })
        }
        "e57" => {
            let reader = E57Reader::from_file(path).context("Failed to open E57 file")?;
            let pcs = reader.pointclouds();
            let mut total_points = 0u64;
            let mut scans = Vec::new();
            let mut first_offset = [0.0; 3];
            let mut first_mat = identity_matrix();

            for (idx, pc) in pcs.iter().enumerate() {
                total_points += pc.records;
                let (tr, mat) = if let Some(tf) = &pc.transform {
                    let m = quat_translation_to_matrix(&tf.rotation, &tf.translation);
                    ([tf.translation.x, tf.translation.y, tf.translation.z], m)
                } else {
                    ([0.0, 0.0, 0.0], identity_matrix())
                };
                if idx == 0 {
                    first_offset = tr;
                    first_mat = mat;
                }
                scans.push(ScanInfo {
                    name: pc.name.clone().unwrap_or_else(|| format!("Scan_{}", idx + 1)),
                    point_count: pc.records,
                    translation: tr,
                    matrix: mat,
                });
            }

            Ok(InspectResult {
                format: "E57".to_string(),
                point_count: total_points,
                offset: first_offset,
                scale: [1.0, 1.0, 1.0],
                bounds_min: [0.0, 0.0, 0.0],
                bounds_max: [0.0, 0.0, 0.0],
                matrix: first_mat,
                scans,
            })
        }
        _ => anyhow::bail!("Unsupported file extension: .{}", ext),
    }
}

fn bake_file(input: &Path, output: &Path, mat: &[f64; 16]) -> Result<()> {
    ensure_different_paths(input, output)?;

    let ext = input
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_lowercase();

    if let Some(parent) = output.parent() {
        if !parent.as_os_str().is_empty() {
            std::fs::create_dir_all(parent)?;
        }
    }

    match ext.as_str() {
        "las" | "laz" => {
            let mut reader = Reader::from_path(input).context("Failed to open LAS/LAZ input")?;
            let in_header = reader.header().clone();
            let mut builder = Builder::from(in_header.clone());
            // Shift header offset by the translation part to preserve i32 precision
            let mut t = *in_header.transforms();
            let (nx, ny, nz) = transform_point(mat, t.x.offset, t.y.offset, t.z.offset);
            t.x.offset = nx;
            t.y.offset = ny;
            t.z.offset = nz;
            builder.transforms = t;

            let out_header = builder.into_header().context("Failed to build output LAS header")?;
            let mut writer = Writer::from_path(output, out_header).context("Failed to create LAS/LAZ output")?;

            let total = in_header.number_of_points().max(1);
            let step = (total / 100).max(10_000);
            let mut count = 0u64;
            let mut last_pct = 0u64;

            for pt_res in reader.points() {
                let mut pt = pt_res?;
                let (px, py, pz) = transform_point(mat, pt.x, pt.y, pt.z);
                pt.x = px;
                pt.y = py;
                pt.z = pz;
                writer.write_point(pt)?;
                count += 1;
                if count % step == 0 {
                    let pct = (count * 100 / total).min(99);
                    if pct > last_pct {
                        last_pct = pct;
                        emit_progress(pct);
                    }
                }
            }
            writer.close()?;
            emit_progress(100);
            Ok(())
        }
        "e57" => {
            let mut reader = E57Reader::from_file(input).context("Failed to open E57 input")?;
            let root_guid = if reader.guid().is_empty() {
                "SuperPCTransform".to_string()
            } else {
                reader.guid().to_string()
            };
            let mut writer = E57Writer::from_file(output, &root_guid)
                .context("Failed to create E57 output")?;

            writer.set_coordinate_metadata(reader.coordinate_metadata().map(|s| s.to_string()));
            writer.set_creation(reader.creation());
            for ext_def in reader.extensions() {
                writer.register_extension(ext_def)?;
            }

            let pcs = reader.pointclouds();
            let total_points: u64 = pcs.iter().map(|p| p.records).sum::<u64>().max(1);
            let step = (total_points / 100).max(10_000);
            let mut processed = 0u64;
            let mut last_pct = 0u64;
            let mut used_guids = HashSet::new();

            for (idx, pc) in pcs.iter().enumerate() {
                let scan_mat = if let Some(tf) = &pc.transform {
                    quat_translation_to_matrix(&tf.rotation, &tf.translation)
                } else {
                    identity_matrix()
                };
                let total_mat = mul_mat4(mat, &scan_mat);

                let ix = pc.prototype.iter().position(|r| r.name == RecordName::CartesianX);
                let iy = pc.prototype.iter().position(|r| r.name == RecordName::CartesianY);
                let iz = pc.prototype.iter().position(|r| r.name == RecordName::CartesianZ);

                let inx = find_unknown_record(&pc.prototype, "nor", "normalX");
                let iny = find_unknown_record(&pc.prototype, "nor", "normalY");
                let inz = find_unknown_record(&pc.prototype, "nor", "normalZ");

                let mut out_prototype = pc.prototype.clone();
                if let (Some(px), Some(py), Some(pz)) = (ix, iy, iz) {
                    out_prototype[px].data_type = RecordDataType::Double { min: None, max: None };
                    out_prototype[py].data_type = RecordDataType::Double { min: None, max: None };
                    out_prototype[pz].data_type = RecordDataType::Double { min: None, max: None };
                }

                let scan_guid = unique_scan_guid(pc, idx, &mut used_guids);
                let iter = reader.pointcloud_raw(pc)?;
                let mut pc_writer = writer.add_pointcloud(&scan_guid, out_prototype)?;
                pc_writer.set_name(pc.name.clone());
                pc_writer.set_description(pc.description.clone());

                if ix.is_some() && iy.is_some() && iz.is_some() {
                    // Reset pose to identity since transform is baked into Cartesian points
                    pc_writer.set_transform(None);
                } else {
                    pc_writer.set_transform(pc.transform.clone());
                }

                for raw_res in iter {
                    let mut vals = raw_res?;
                    if let (Some(px), Some(py), Some(pz)) = (ix, iy, iz) {
                        let x = vals[px].to_f64(&pc.prototype[px].data_type)?;
                        let y = vals[py].to_f64(&pc.prototype[py].data_type)?;
                        let z = vals[pz].to_f64(&pc.prototype[pz].data_type)?;
                        let (nx, ny, nz) = transform_point(&total_mat, x, y, z);
                        vals[px] = RecordValue::Double(nx);
                        vals[py] = RecordValue::Double(ny);
                        vals[pz] = RecordValue::Double(nz);
                    }
                    if let (Some(pnx), Some(pny), Some(pnz)) = (inx, iny, inz) {
                        let nx = vals[pnx].to_f64(&pc.prototype[pnx].data_type)?;
                        let ny = vals[pny].to_f64(&pc.prototype[pny].data_type)?;
                        let nz = vals[pnz].to_f64(&pc.prototype[pnz].data_type)?;
                        let (rx, ry, rz) = transform_normal(&total_mat, nx, ny, nz);
                        vals[pnx] = record_value_from_f64(&pc.prototype[pnx].data_type, rx)?;
                        vals[pny] = record_value_from_f64(&pc.prototype[pny].data_type, ry)?;
                        vals[pnz] = record_value_from_f64(&pc.prototype[pnz].data_type, rz)?;
                    }
                    pc_writer.add_point(vals)?;
                    processed += 1;
                    if processed % step == 0 {
                        let pct = (processed * 100 / total_points).min(99);
                        if pct > last_pct {
                            last_pct = pct;
                            emit_progress(pct);
                        }
                    }
                }
                if let Some(bounds) = normalize_index_bounds(pc) {
                    pc_writer.set_index_bounds(Some(bounds));
                }
                pc_writer.finalize()?;
            }
            writer.finalize()?;
            emit_progress(100);
            Ok(())
        }
        _ => anyhow::bail!("Unsupported file extension: .{}", ext),
    }
}

fn main() -> Result<()> {
    let cli = Cli::parse();
    match cli.command {
        Commands::Inspect { input } => {
            let res = inspect_file(&input)?;
            println!("{}", serde_json::to_string_pretty(&res)?);
        }
        Commands::Bake { input, output, matrix } => {
            let mat = parse_matrix(&matrix)?;
            bake_file(&input, &output, &mat)?;
            println!("OK");
        }
    }
    Ok(())
}
