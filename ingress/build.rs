use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();

    if target_os == "linux" {
        // Prevent bundled static libs (e.g. ring, boringssl) from exporting symbols
        // or being interposed by OpenSSL inside the host .NET process.
        let manifest_dir = env::var("CARGO_MANIFEST_DIR").unwrap_or_default();
        let exports_map = format!("{manifest_dir}/exports.map");
        println!("cargo:rerun-if-changed={exports_map}");
        println!("cargo:rustc-cdylib-link-arg=-Wl,--exclude-libs,ALL");
        println!("cargo:rustc-cdylib-link-arg=-Wl,-Bsymbolic");
        println!("cargo:rustc-cdylib-link-arg=-Wl,--version-script={exports_map}");
    } else if target_os == "macos" {
        for sym in [
            "_edge_start",
            "_edge_reload_config",
            "_edge_allow_client",
            "_edge_compute_ipv6_token",
            "_edge_compute_ipv4_target",
            "_edge_get_stats_json",
            "_edge_clear_cert_cache",
            "_edge_list_connections_json",
            "_edge_kill_connection",
            "_edge_set_connection_degradation",
            "_edge_get_roto_errors_json",
            "_edge_generate_ech_key_json",
            "_edge_stop",
            "_edge_free_string",
        ] {
            println!("cargo:rustc-cdylib-link-arg=-Wl,-exported_symbol,{sym}");
        }
    }
}
