# go-linux と cs-linux の機能対比

できることの比較です。仕組みは [go-linux-cs-linux-implementation.md](go-linux-cs-linux-implementation.md) を参照してください。基準の版と記号は [README](README.md) にあります。

## マシンの起動と操作

| 機能 | go-linux | cs-linux | 備考 |
| --- | --- | --- | --- |
| カーネルの起動・停止 | ✅ `linux.New` / `Close` | ✅ `Machine` / `RunAsync` / `Dispose` | 同じ unkernel v0.3.0-261207-8a09fc1 |
| 既定のシステム | BusyBox の initramfs | BusyBox の initramfs | |
| メモリサイズの指定 | ✅ `Limits.MemoryBytes`（既定 256 MiB） | ✅ `MachineConfig.MemoryBytes`（既定 256 MiB） | |
| カーネルコマンドライン | ✅（CLI `console -append`） | ✅ `Cmdline` / `--cmdline` | |
| initramfs の差し替え | ― | ✅ `Initrd` / `--initrd` | |
| 対話コンソール | ✅ `golinux console` | ✅ `cslinux`（raw 端末、Ctrl-] で停止） | |
| コマンドの実行 | ✅ `Exec`、os/exec 風の `Command`（パイプ、シグナル、pty、終了コード） | ✅ `ExecAsync`、`StartProcessAsync`（stdin/stdout/stderr のストリーム、終了コード、`Terminal` で pty、`Resize`）。CLI は `-c`、`--`、`-t` | |
| 実行タイムアウト・出力上限 | ✅ `Limits` | ✅ `MachineConfig.ExecTimeout`、`MaxExecOutputBytes`、`CancellationToken` | |
| 環境変数・作業ディレクトリ・ユーザー | ✅ `Process`、コマンドごとにも指定可 | ✅ `GuestCommand` の `Env` / `Dir` / `User`、CLI `-e` / `-w` / `-u` | |
| シグナル送信 | ✅ | ✅ `GuestProcess.Signal` | |

## ファイルとディスク

| 機能 | go-linux | cs-linux |
| --- | --- | --- |
| ブロックデバイス | ✅ `/dev/wda` から最大 16 台 | ✅ `Disks`、`--disk` / `--disk-ro` |
| ディストリビューションのイメージ（erofs/ext4、kwroot ラベル） | ✅ `Image`、`OpenImageFile` | ✅ `MachineConfig.Image = DistroImage.Open(path)`、CLI `--distro`。マウント、ホストプログラム、スナップショットも使える。`Image` は `MachineImage`（`DistroImage` と `OciImage` の基底） |
| ゲストのファイル操作 API | ✅ `vm.FS(ctx)`（書き込み可能な `io/fs.FS`） | ✅ `Machine` の非同期メソッド（`StatAsync`、`ReadDirectoryAsync`、`ReadLinkAsync`、`ReadFileAsync`/`WriteFileAsync`、`CreateDirectoryAsync`、`DeleteAsync`、`MoveAsync`、`CreateSymbolicLinkAsync`/`CreateHardLinkAsync`、`SetModeAsync`、`SetOwnerAsync`、`SetTimesAsync`、`ExistsAsync`）。`io/fs.FS` のような開いたままのファイルはなく、時刻は秒単位 |
| tar でのコピー | ✅ `CopyTo` / `CopyFrom` | ✅ `CopyToAsync` / `CopyFromAsync`、CLI `--put` / `--get` |
| ホストのディレクトリのマウント | ✅ `Mount`、`OpenHostDir`（9P、`os.Root` で閉じ込める）。任意の `io/fs.FS` もマウントできる | ✅ `MachineConfig.Mounts`（`Mount(hostPath, guestPath, readOnly)`）、CLI `-v <host>:<guest>[:ro]`。9P、パスを 1 要素ずつたどり symlink を通らないことで閉じ込める。ホストのディレクトリのみ（`io/fs.FS` 相当はなし） |
| ホストの関数をゲストのプログラムとして実行 | ✅ `Program`（`Process` でゲストのファイル、子プロセス、パイプ、`Dial`。`Limits.MaxHostPrograms`） | ✅ `MachineConfig.Programs`（`HostProgram(path, async (process, ct) => exitCode)`）。`HostProgramProcess` で引数・環境変数・stdin/stdout/stderr（`Stream`）、ファイル操作、ディレクトリ一覧、`CreatePipeAsync`、`StartAsync`（子プロセス、`WaitAsync`/`SignalAsync`）、`DialAsync`。`MaxHostPrograms`（既定 32）。ゲスト側は go-linux のヘルパーをそのまま使う。復元時は保存時のプログラムを消して新しい設定のものを置く |

## コンテナと OCI

| 機能 | go-linux | cs-linux |
| --- | --- | --- |
| OCI イメージの load / キャッシュ | ✅ `oci.Load`（OCI イメージレイアウトのディレクトリか tar、`docker save` の tar）、`oci.Open`/`List`/`Remove`、`Image.WriteTo` / `oci.Read` | ✅ `OciImage.Load`（同じ 3 形式）、`Open`/`List`/`Remove`、`WriteTo` / `Read`。CLI `--image`。gzip と zstd のレイヤー。変換結果は go-linux と同じ形式（EROFS の中身は構築時刻以外バイト単位で一致、末尾の設定も同じ形式）で、互いに開ける。linux/arm64 のみ |
| OCI イメージの pull | ✅ `oci.Pull`（レジストリ、トークン認証、ユーザー名とパスワード）、参照での `Open`/`Find`/`Remove` | ✅ `OciImage.PullAsync`（同じ。`OciOptions.Username`/`Password`/`HttpClient`）、参照・ID・ID の先頭での `Open`/`Remove`、`List` の `References`。CLI の `--image` は参照も受け、キャッシュになければ pull する（`CSLINUX_REGISTRY_USER`/`PASSWORD`） |
| イメージの中でのプログラム実行 | ✅ `Config.Image` に `OCIImage`：ユーザー、環境変数、作業ディレクトリをイメージに従わせ、PID 名前空間と init を持たせる（`docker run --init` 相当）。FS、コピー、マウント、Program もイメージのルートで動く | ✅ `MachineConfig.Image`：同じ。`GuestCommand` の `User`/`Dir`/`Env` で上書きできる。ファイル操作 API、`--put`/`--get`、マウント、ホストのプログラムもイメージのルートで動く。`KillImageProgramsAsync` で残ったプログラムを終わらせる |
| イメージの entrypoint を実行 | ✅ `Entrypoint` | ✅ `EntrypointCommand(args)`（引数がなければ Cmd）。CLI は `--image` だけならそれを実行する |
| ヘルスチェック・待ち合わせ | ✅ `WaitFor` / `WaitHealthy` | ✅ `WaitForAsync`（ゲストのポートが接続を受けるまで待つ）、`WaitHealthyAsync`（イメージの `CMD`/`CMD-SHELL` を 50 ms ごとに成功するまで実行） |
| Docker Engine API サーバー | ✅ `engine` パッケージ、`golinux dockerd` | ✅ `CsLinux.Engine`（`DockerEngine`、`DockerDaemon.Listen`）、`cslinux dockerd`（TCP と unix ソケット）。同じ API 1.47 の同じ範囲（イメージ、コンテナ、attach、exec、`docker cp`、ネットワーク）。ユーザー定義ネットワーク上のコンテナは名前とエイリアスで互いに通信できる。UDP ポートも公開できる |
| docker 風 CLI | ✅ `golinux run/pull/save/images/rmi` | ✅ `cslinux run/pull/save/images/rmi`（`run` は `-p -v -e -w -u -m --allow --entrypoint -t -i`、既定 512 MiB。Ctrl-C でイメージの停止シグナル、10 秒後に KILL。終了後に残ったプログラムを止める）。従来のオプション形式もそのまま使える |

## ネットワーク

| 機能 | go-linux | cs-linux |
| --- | --- | --- |
| ゲストからの外向き通信 | ✅ ユーザーモードの TCP/IP、許可リストで制御 | ✅ 同じ（`MachineConfig.Network` の `Allow`/`Deny`/`Permit`、CLI `--allow`/`--deny`/`--allow-private-ip`）。`Connect` フック（`NetworkConfig.Connect`：許可された TCP 接続・UDP フローのホスト側を、別の宛先やこのプロセス内のサーバーへの `Stream` にする）もある |
| ゲストのポートへ接続 | ✅ `vm.Dial`（ネットワークなしでも可） | ✅ `DialAsync`（tcp、unix、udp。ネットワークなしでも可）。udp は `Write` 1 回が 1 データグラム、`Read` 1 回が 1 データグラム（`IsDatagram`）。unix はテストなし（ゲストに unix ソケットのサーバーがないため。go-linux も同じ） |
| ポート公開 | ✅ `vm.Publish`、CLI `-p` | ✅ `Publish("tcp"|"udp", ...)`、CLI `-p HOST:GUEST[/udp]`。udp は送信元ごとに 1 本のフローで、1 分やり取りがなければ忘れる |
| 複数マシンのネットワーク | ✅ `linux.Network` | ✅ `MachineNetwork`（`NetworkConfig.Join`/`Name`/`Aliases`/`Disconnected`）。名前とエイリアスで TCP、`Listen` でこのプロセスのサーバーを置く、`DialAsync`、`Connect`/`Disconnect`。ゲストのホスト名はネットワーク上の名前になる |
| vsock | ✅ `Dial`、ホスト側の待ち受け | ✅ `DialVsockAsync`、`ListenVsock` |

## スナップショットと性能

| 機能 | go-linux | cs-linux |
| --- | --- | --- |
| スナップショット・復元 | ✅（復元 2–3 ms） | ✅ `Machine.SnapshotAsync()` → `MachineSnapshot`（`WriteTo`/`Read` でファイルに保存）、`Machine.Restore(snapshot, config)`。動いていたプロセスもそのまま続く。1 つのスナップショットから何台でも復元でき、復元したマシンからもスナップショットを取れる。同じカーネルのビルドとイメージが必要。保存は約 30 ms（起動直後で使用中のページ 14 MiB）、復元から最初のコマンドの応答まで約 60 ms（JIT 実行時） |
| ゲスト用 JIT | ✅ RegionJIT（2.1–6 倍）、BasicBlockJIT（4–13 倍）。arm64 の Linux/macOS のみ | ✅ 両方。x64 / arm64 どちらでも動く（Native AOT では無効）。RegionJIT 相当：`MachineConfig.Jit = GuestJit.Region`（CLI `--jit`）。kwemu が出す wasm を IL（`DynamicMethod`）にコンパイルし、.NET の JIT がネイティブコードにする。BasicBlockJIT 相当：`GuestJit.BasicBlock`（CLI `--jit=block`）。ゲストの arm64 の基本ブロックを 1 つずつ IL にする。go-linux の `BenchmarkGuest` と同じスクリプトをウォームアップ後に測ると（x64 4 コア、`bench/CsLinux.Bench`）、RegionJIT はシェルのループ 2.5 倍・sort 1.9 倍・sha256sum 6.6 倍で go-linux の RegionJIT の公称値（arm64）以上、ファイル 0.8 倍・プロセス生成 0.9 倍。BasicBlock は x64 では機械語を直接生成し（arm64 ホストは IL）、ループ 12.4 倍・`/proc/uptime` 10.7 倍・sort 5.2 倍・sha256sum 13.5 倍・ファイル 1.2 倍・プロセス生成 1.1 倍（交互に 3 回測った中央値。このマシンでは 1〜2 割ばらつく）。go-linux の BasicBlockJIT（12.8 / 4.1 / 12 / 1.1 / 1.4 倍）に sha256sum・sort・ファイルは届き、ループは近いがまだ届かない（ページをまたぐベースレジスタでのソフトウェア TLB の確認とリージョン間のレジスタの受け渡しの分）。プロセス生成は今回の測定では前のビルドも 1.1 倍（以前の測定では 1.4 倍）。`Machine.JitStats` で統計 |
| 1 回の Exec | 0.9 ms と README に記載 | 約 4 ms（起動済みのマシンで `true` を 20 回） |
| 起動時間（シェルの準備まで） | 約 23 ms と README に記載（スナップショットを含む計測） | 約 0.1–1 s（事前コンパイルの有無による） |
| ゲストの速度（JIT なし、同じカーネル） | シェルのループ 2.5 s、`dd 8M \| sha256sum` 1.3 s | ReadyToRun で 2.2 s / 1.0 s、JIT のみで 3.5 s / 1.8 s（アウトライン化したカーネルでは 3.8 s / 1.2 s） |

## 対応プラットフォームとテスト

| 項目 | go-linux | cs-linux |
| --- | --- | --- |
| 完全対応 | Linux、macOS（amd64、arm64） | Linux x64 で確認済み |
| 一部対応 | Windows（ガードページなし、JIT なし） | macOS、Windows、arm64 は未確認（ランタイムは mmap / VirtualAlloc の両方に対応） |
| テスト | 各パッケージの単体テスト、ベンチマーク、3 OS の CI、カバレッジ 90% 以上 | CI でスモークテスト（`scripts/smoke-test.sh`：出力、終了コード、stdin、環境変数、タイムアウト、コピー、pty） |
