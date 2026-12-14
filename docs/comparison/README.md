# Comparison documents

Tables comparing cs-linux with [goccy/go-linux](https://github.com/goccy/go-linux), the project it follows.
They are updated together with the code. The comparison of wasm2go and wasm2cs is in
[wasm2cs's docs/comparison](https://github.com/guitarrapc/wasm2cs/tree/main/docs/comparison).

| Document | Covers |
| --- | --- |
| [go-linux-cs-linux-features.md](go-linux-cs-linux-features.md) | go-linux and cs-linux, feature by feature (what each can do) |
| [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md) | go-linux and cs-linux, implementation by implementation (how each does it) |

## Versions compared

| Project | Version |
| --- | --- |
| goccy/go-linux | 5ae4ccd (2026-12-13), linuxwasm2go v0.2.0 |
| goccy/linux-wasm | 0fbefae (2026-12-12) |
| cs-linux | this repository as it is (the kernel: the LinuxWasm2Cs package it references) |

## Symbols

- ✅ supported
- 🟡 partly supported, or implemented but not tested
- ❌ not supported
- ― not applicable

## How they are kept up to date

- A change that adds or changes a feature updates its rows in the same PR.
- Moving to a newer version of the other project updates "Versions compared" above.
