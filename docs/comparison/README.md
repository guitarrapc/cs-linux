# 対比ドキュメント

cs-linux を、手本にしている [goccy/go-linux](https://github.com/goccy/go-linux) と比べた表です。
実装を進めるたびに更新します。wasm2go と wasm2cs の対比は
[wasm2cs の docs/comparison](https://github.com/guitarrapc/wasm2cs/tree/main/docs/comparison) にあります。

| ドキュメント | 内容 |
| --- | --- |
| [go-linux-cs-linux-features.md](go-linux-cs-linux-features.md) | go-linux と cs-linux の機能対比（できること） |
| [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md) | go-linux と cs-linux の実装対比（どうやっているか） |

## 比較の基準

| プロジェクト | 版 |
| --- | --- |
| goccy/go-linux | 5ae4ccd (2026-12-13)、linuxwasm2go v0.2.0 |
| goccy/linux-wasm | 0fbefae (2026-12-12) |
| cs-linux | このリポジトリの現行版（wasm2cs はサブモジュールの版） |

## 記号

- ✅ 対応
- 🟡 一部対応、または実装済みだがテストしていない
- ❌ 未対応
- ― 該当しない

## 更新のルール

- 機能を追加・変更したら、同じ PR で該当する行を更新します。
- 相手側の版を上げたら、上の「比較の基準」も更新します。
