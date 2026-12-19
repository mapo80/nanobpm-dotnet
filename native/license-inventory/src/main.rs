//! Writes the third-party license inventory of `nanobpm_worker`.
//!
//! Usage (run by `scripts/build-native.sh`):
//!
//! ```text
//! cargo metadata --format-version 1 --manifest-path native/Cargo.toml \
//!     --filter-platform <triple> \
//!   | cargo run --manifest-path native/license-inventory/Cargo.toml -- <licenses-dir>
//! ```
//!
//! It is a separate package so that it builds in seconds, without the engine.
//!
//! Reads `cargo metadata` JSON on stdin, walks the worker's normal (non-dev,
//! non-build) dependency graph and writes `<licenses-dir>/THIRD-PARTY.txt`
//! listing every crate with its version, license expression and source, plus
//! `<licenses-dir>/third-party/<crate>-<version>/` with the license and notice
//! files each crate ships. Crates only reachable through a procedural macro run
//! at compile time and are listed separately: none of their code is in the
//! binary.

use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};

use serde_json::Value;

struct Package {
    name: String,
    version: String,
    license: String,
    source: String,
    dir: PathBuf,
    proc_macro: bool,
}

fn text(value: &Value, field: &str) -> String {
    value[field].as_str().unwrap_or_default().to_string()
}

fn is_license_file(name: &str) -> bool {
    let upper = name.to_ascii_uppercase();
    [
        "LICENSE",
        "LICENCE",
        "COPYING",
        "NOTICE",
        "COPYRIGHT",
        "UNLICENSE",
    ]
    .iter()
    .any(|prefix| upper.starts_with(prefix))
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let out_dir = PathBuf::from(
        std::env::args()
            .nth(1)
            .ok_or("usage: license-inventory <licenses-dir>")?,
    );
    let mut input = String::new();
    std::io::stdin().read_to_string(&mut input)?;
    let metadata: Value = serde_json::from_str(&input)?;

    let mut packages = BTreeMap::new();
    for p in metadata["packages"].as_array().ok_or("no packages")? {
        let proc_macro = p["targets"].as_array().is_some_and(|targets| {
            targets.iter().any(|t| {
                t["kind"]
                    .as_array()
                    .is_some_and(|k| k.iter().any(|k| k == "proc-macro"))
            })
        });
        let manifest = PathBuf::from(text(p, "manifest_path"));
        packages.insert(
            text(p, "id"),
            Package {
                name: text(p, "name"),
                version: text(p, "version"),
                license: p["license"]
                    .as_str()
                    .map(str::to_string)
                    .unwrap_or_else(|| format!("see {}", text(p, "license_file"))),
                source: p["repository"]
                    .as_str()
                    .map(str::to_string)
                    .unwrap_or_else(|| text(p, "source")),
                dir: manifest.parent().map(Path::to_path_buf).unwrap_or_default(),
                proc_macro,
            },
        );
    }

    // Normal dependency edges of the resolved graph.
    let mut edges: BTreeMap<String, Vec<String>> = BTreeMap::new();
    for node in metadata["resolve"]["nodes"]
        .as_array()
        .ok_or("no resolve")?
    {
        let deps = node["deps"]
            .as_array()
            .into_iter()
            .flatten()
            .filter(|d| {
                d["dep_kinds"]
                    .as_array()
                    .is_some_and(|kinds| kinds.iter().any(|k| k["kind"].is_null()))
            })
            .map(|d| text(d, "pkg"))
            .collect();
        edges.insert(text(node, "id"), deps);
    }
    let root = text(&metadata["resolve"], "root");

    // Breadth-first walk; a procedural macro and everything below it only
    // runs inside the compiler.
    let mut shipped = BTreeSet::new();
    let mut build_time = BTreeSet::new();
    let mut queue = VecDeque::from([(root.clone(), false)]);
    while let Some((id, under_macro)) = queue.pop_front() {
        let macro_here = under_macro || packages.get(&id).is_some_and(|p| p.proc_macro);
        let set = if macro_here {
            &mut build_time
        } else {
            &mut shipped
        };
        if !set.insert(id.clone()) {
            continue;
        }
        for dep in edges.get(&id).into_iter().flatten() {
            queue.push_back((dep.clone(), macro_here));
        }
    }
    shipped.remove(&root);
    build_time.retain(|id| !shipped.contains(id));

    let third_party_dir = out_dir.join("third-party");
    fs::create_dir_all(&third_party_dir)?;
    let mut report = String::from(
        "Third-party software in nanobpm_worker\n\
         ======================================\n\n\
         Crates compiled into the binary (name, version, license, source):\n\n",
    );
    let list = |ids: &BTreeSet<String>, report: &mut String| -> std::io::Result<()> {
        let mut sorted: Vec<&Package> = ids.iter().filter_map(|id| packages.get(id)).collect();
        sorted.sort_by(|a, b| (&a.name, &a.version).cmp(&(&b.name, &b.version)));
        for p in sorted {
            report.push_str(&format!(
                "  {} {}\n    License: {}\n    Source:  {}\n",
                p.name, p.version, p.license, p.source
            ));
            let target = third_party_dir.join(format!("{}-{}", p.name, p.version));
            let mut copied = false;
            if let Ok(entries) = fs::read_dir(&p.dir) {
                for entry in entries.flatten() {
                    let name = entry.file_name().to_string_lossy().to_string();
                    if entry.path().is_file() && is_license_file(&name) {
                        fs::create_dir_all(&target)?;
                        fs::copy(entry.path(), target.join(&name))?;
                        copied = true;
                    }
                }
            }
            if !copied {
                report.push_str(if p.name == "nanobpmn-engine-core" {
                    "    (the crate ships no license file; license text and attribution in nano-bpm/)\n"
                } else {
                    "    (the crate ships no license file; see the license expression)\n"
                });
            }
        }
        Ok(())
    };
    list(&shipped, &mut report)?;
    report.push_str(
        "\nBuild-time only (procedural macros and their dependencies; none of\n\
         their code is in the binary):\n\n",
    );
    list(&build_time, &mut report)?;
    report.push_str(
        "\nLicense and notice files shipped by each crate are in third-party/<crate>-<version>/.\n",
    );
    fs::write(out_dir.join("THIRD-PARTY.txt"), report)?;
    Ok(())
}
