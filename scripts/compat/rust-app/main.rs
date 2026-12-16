// scripts/compat/guest.sh: a cargo project's main.rs (regex, serde_json and sha2 from crates.io).
// The line it prints is checked there.
use sha2::{Digest, Sha256};

fn main() {
    let re = regex::Regex::new(r"(?i)([a-z]+)(\d+)").unwrap();
    let text: String = (0..20000).map(|i| format!("abc{} XyZ{} ", i, i * 7)).collect();
    let n: usize = re.captures_iter(&text).map(|c| c[2].len()).sum();
    let v: serde_json::Value =
        serde_json::from_str(&serde_json::json!({"a": (0..1000).collect::<Vec<_>>(), "b": "x"}).to_string()).unwrap();
    let h = Sha256::digest(text.as_bytes());
    let mut s: u64 = 0;
    for i in 0..50_000_000u64 {
        s = (s + i * i) % 1000003;
    }
    println!("{} {} {:x} {}", n, v["a"].as_array().unwrap().len(), h, s);
}
