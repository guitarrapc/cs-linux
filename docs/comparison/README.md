# Comparison documents

Tables comparing cs-linux with [goccy/go-linux](https://github.com/goccy/go-linux), the project it follows, and with
[mayuki/Rulidot](https://github.com/mayuki/Rulidot), another .NET host of the same kernel, and with
[nwtgck/kakuji](https://github.com/nwtgck/kakuji), a Rust tool that runs its own Linux (not unkernel's) in an unprivileged process.
They are updated together with the code. The comparison of wasm2go and wasm2cs is in
[wasm2cs's docs/comparison](https://github.com/guitarrapc/wasm2cs/tree/main/docs/comparison).

| Document | Covers |
| --- | --- |
| [go-linux-cs-linux-features.md](go-linux-cs-linux-features.md) | go-linux and cs-linux, feature by feature (what each can do) |
| [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md) | go-linux and cs-linux, implementation by implementation (how each does it) |
| [rulidot-cs-linux.md](rulidot-cs-linux.md) | Rulidot and cs-linux: how each runs the kernel and the guest's CPU, isolation, features |
| [kakuji-cs-linux.md](kakuji-cs-linux.md) | kakuji and cs-linux: kernel and CPU, memory (free page reporting), isolation, features |
| [speed.md](speed.md) | the latest run of the same workloads on cs-linux, go-linux, Rulidot and kakuji, each with its interpreter, JIT and hypervisor: conditions, commands to reproduce it, charts with the tables collapsed; and each tool's size on disk |

## Versions compared

| Project | Version |
| --- | --- |
| goccy/go-linux | 951bb75 (2026-12-23, v0.2.0 + 5), linuxwasm2go v0.4.0 (the wasm64 SMP kernel) |
| goccy/linux-wasm | 0fbefae (2026-12-12) |
| mayuki/Rulidot | 4bce5e9 (2026-12-22, release v0.3.0) for [rulidot-cs-linux.md](rulidot-cs-linux.md), which is not kept up with newer versions; [speed.md](speed.md) names the version each measurement used |
| nwtgck/kakuji | 6dc4b85 (`develop`, 2026-12-21, v0.2.0 + 1; release v0.2.0 = 5be7ca0) for [kakuji-cs-linux.md](kakuji-cs-linux.md); [speed.md](speed.md) names the version each measurement used |
| cs-linux | this repository as it is (the kernel: the LinuxWasm2Cs package it references) |

## Symbols

- ✅ supported
- 🟡 partly supported, or implemented but not tested
- ❌ not supported
- ― not applicable

## How they are kept up to date

- A change that adds or changes a feature updates its rows in the same PR.
- Moving to a newer version of the other project updates "Versions compared" above.
- A scheduled review, twice a week, reads the pull requests merged into this repository since `reviewed.commit` in `upstream.json`, fixes the rows they made stale (and rows for features no table has yet) in one pull request, and moves `reviewed` on to the commit it checked.
- `upstream.json` records the commit of goccy/go-linux and nwtgck/kakuji these documents were last checked against. When one moves, the `upstream-sync` workflow opens an issue labelled `upstream-sync` with the new commits; the pull request that closes it updates the rows they affect, `upstream.json` and "Versions compared" (see [docs/github-actions.md](../github-actions.md#following-upstream)). kakuji's entry (its default branch, `develop`) is `"kind": "competitor"`: its issue asks for the rows in [kakuji-cs-linux.md](kakuji-cs-linux.md) and, when its commits can change speed, for the workloads in [speed.md](speed.md) to be run again on both, side by side. `upstream.json` also follows pithings/unkernel's `main` (`"kind": "kernel"`, the kernel and reference host) so its changes reach the host and the block JIT between releases; that entry is not a comparison target.
- Rulidot is not in `upstream.json`: its changes open no issue, and the scheduled review does not read them. [rulidot-cs-linux.md](rulidot-cs-linux.md) stays at the version above, with only cs-linux's side of it kept current; [speed.md](speed.md) measures the Rulidot of the day it is run.
