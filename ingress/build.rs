use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();

    if target_os == "linux" {
        // Prevent bundled static libs (e.g. ring, boringssl) from exporting symbols
        // or being interposed by OpenSSL inside the host .NET process.
        println!("cargo:rustc-cdylib-link-arg=-Wl,--exclude-libs,ALL");
        println!("cargo:rustc-cdylib-link-arg=-Wl,-Bsymbolic");
    } else if target_os == "macos" {
        for sym in [
            "_edge_start",
            "_edge_reload_config",
            "_edge_allow_client",
            "_edge_compute_ipv6_token",
            "_edge_compute_ipv4_target",
            "_edge_get_stats_json",
            "_edge_stop",
            "_edge_free_string",
        ] {
            println!("cargo:rustc-cdylib-link-arg=-Wl,-exported_symbol,{sym}");
        }
    }
}
