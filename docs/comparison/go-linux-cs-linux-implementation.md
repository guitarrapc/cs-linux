# go-linux と cs-linux の実装対比

仕組みの比較です。何ができるかは [go-linux-cs-linux-features.md](go-linux-cs-linux-features.md) を参照してください。基準の版は [README](README.md) にあります。

## カーネルの用意

| 項目 | go-linux | cs-linux |
| --- | --- | --- |
| 元の wasm | unkernel `unkernel-up.wasm` v0.3.0-261207-8a09fc1（SHA-256 で固定） | 同じ |
| 前処理 | linux-wasm の `kwslots` で `kw_run` や TLB フラッシュを差し替え可能なテーブルスロット（8622–8625）経由に書き換える | なし（そのまま変換） |
| 変換 | wasm2go v0.7.0 → `github.com/goccy/linuxwasm2go`（p0–p6 の約 480 MB の Go） | `scripts/gen-kernel.sh` で wasm2cs → `src/CsLinux.Kernel/Generated`（約 53 MB の C#、14 ファイル） |
| 配布 | 生成済みの Go モジュールを依存として取得 | 生成物はリポジトリに入れず、ビルド前に生成する |
| initramfs とコマンドライン | カスタムセクションから取り出して埋め込む | 同じ（埋め込みリソース） |
| ビルド時間 | Go コンパイラによる | Roslyn で約 75 s、ReadyToRun 込みの publish で約 2 分 |

## ホスト ABI

| import | go-linux | cs-linux |
| --- | --- | --- |
| `fd_write` | fd 1/2 をコンソールへ | fd 1 をコンソールへ、fd 2 はパニック文として保持 |
| `fd_read` | キューにあるコンソール入力 | 同じ（空なら EAGAIN） |
| `path_open` など | 読み取り専用の preopen ディレクトリに "initrd" だけを置く | 同じ（fd 3） |
| `clock_time_get` | 時計、停止点、IRQ 配送点を兼ねる | 時計と IRQ 配送 |
| `poll_oneoff` | アイドル待ち（タイマー、wake チャネル、done を select） | アイドル待ち（`SemaphoreSlim` をタイムアウト付きで待つ） |
| `random_get` | crypto/rand | `RandomNumberGenerator` |
| `proc_exit` | 停止またはパニック | 同じ（253 はパニック） |
| `wasm_switch_to` | 下の「タスク切り替え」を参照 | 下の「タスク切り替え」を参照 |
| ブロックデバイス | 同期処理。`submit` で全部済ませ、`reap` は 0 | 同じ方式 |
| ネットワーク（`net_*`） | 実装あり（下の「ネットワーク」） | 同じ。ゲスト宛てフレームは最大 4,096 のキューに積み、空から非空になったときだけ IRQ 2 を上げる。`net_send` はゲストのメモリを借りたままスタックに渡し、残すものだけコピーする |
| vsock（`vsock_*`） | `internal/vsock`：virtio-vsock のパケット（44 バイトのヘッダ）、クレジット制御（256 KiB の窓）、shutdown/reset | `Vsock.cs`：go-linux の移植。ゲスト宛てのパケットはキューに積み IRQ 6 を上げる |
| ゲストのポートへ接続・ポート公開 | `Dial` はゲストに自前の転送プログラムを置き、vsock 1018 越しにゲスト内の TCP ポートへつなぐ。`Publish` はホストで待ち受け、接続ごとに `Dial` してつなぐ | 同じ。埋め込みのゲスト用ヘルパーを `forward` の名前で `setsid` で起動し（初回の接続で、ヘルパーが未導入なら導入してから）、vsock 1018 に Dial フレーム（network、address、timeout）を送って errno の Reply を待つ。errno は `SocketException` に変換する。`GuestConnection`（`Stream`）は vsock 接続そのもので、`ShutdownWrite` は vsock の送信側 shutdown。udp は 2 バイトの長さ付きでデータグラムを区切る。`PublishedPort` は tcp なら `TcpListener` で受けて双方向にコピー（片側クローズ付き）、udp なら `Socket` で受け、送信元ごとに `DialAsync("udp")` したフローを持ち、返答を送信元へ返す（1 分の無通信で破棄）。以前は BusyBox `nc` を使っていたが、UDP で閉じないため置き換えた |
| ゲストのファイル操作 | `FS` はゲストに hostprog のプロセスを 1 つ置き、vsock 越しのやり取りで open/stat/readdir などをゲストのカーネルに直接頼む | ゲスト側の補助プログラムは置かず、操作ごとにセッションサービスで BusyBox の `stat -c`、`find -exec stat … -print0`（改行を含む名前も扱える）、`mkdir`、`rm`/`rmdir`、`mv`、`ln`、`chmod`、`chown -h`、`touch -h -d @秒` を root で実行する。パスはシェルを通さず引数で渡す。1 回あたり Exec 1 回分（約 4 ms、ディレクトリ一覧は項目ごとに `stat` 1 回）かかる。ゲストのエラー文から `FileNotFoundException` などに変換する |
| `snapshot_point` | 実装あり | 実装あり（要求がないときは EBUSY） |
| `kw_host_jit_*` | RegionJIT の実装 | `Jit/JitHost.cs`：`GuestJit.Region` のとき `caps` が 1。`compile` は kwemu のスロット（テーブルの 7598–8621、スタブの型）にだけ入れる。`free` でスタブに戻す |
| `kw_run`・`kw_set_pgd`・`kw_flush_tlb_all`・`kw_flush_tlb_range` | BasicBlockJIT がテーブルのスロット（8622–8625）を差し替え、元の kwemu の関数も呼ぶ | 同じ。wasm2cs の `--table-calls` でカーネルの直接呼び出しを `call_indirect` にし、関数をテーブル 0 の末尾（8622–8625）に足す。`GuestJit.BasicBlock` のとき `Jit/Block/BlockCpu.cs` がスロットの名前を確かめて差し替える |
| その他のドライバ | ENODEV | ENODEV |

## 実行の仕組み

| 項目 | go-linux | cs-linux |
| --- | --- | --- |
| タスク切り替え | カーネルのスタックごとに `iter.Pull` のコルーチン。ドライバのループが次のスタックを再開する | カーネルのスタックごとに OS スレッド（スタック 256 MB）。`SemaphoreSlim` で実行権を渡す |
| 新しいタスク | 新しいコルーチンで `RetFromFork` を呼ぶ | 新しいスレッドで `ret_from_fork(prev, next)` を呼ぶ |
| 停止 | `stackDropped` の panic で各スタックを巻き戻す。ステップ上限（65,536）で割り込む | `StackDropped` 例外で各スレッドを巻き戻す |
| IRQ | ホストのゴルーチンがアトミック変数に OR し、時計・poll・yield のときにゲストの IRQ ワードへ写す | ホスト側でビットを貯め、カーネルスレッドがゲストの IRQ ワードへ OR する |
| メモリ | `MemoryBytes` を wasm ページに丸めて予約し、そこまで grow して上限を固定する | 同じ方針（`LinearMemory` を予約サイズで作り、grow する） |
| 境界チェック | ガードページ（フォールトを trap に変換） | `--no-bounds-checks` とガード領域（フォールトはプロセスの終了） |
| コンソール | WASI の fd 0/1/2 | WASI の fd 0/1/2、CLI が stty で raw 端末にする |
| コマンド実行 | ホストが vsock 1022 の `kwtty` に枠付きプロトコルで接続する（OPEN、DATA、EXIT、SIGNAL など）。拒否されたら 2 ms ごとに再接続 | 同じ（`GuestProcess.cs` が `internal/session` の移植）。pipes モードのみ |
| ネットワーク | 自前のユーザーモード TCP/IP（ARP、DHCP、DNS、10.0.2.0/24）。ゲストの TCP/UDP を終端し、ポリシーを確認してからホストのソケットで接続する | `internal/netstack`・`netrule`・`egress` の移植（`Net/NetStack*.cs`、`Net/Egress.cs`）。同じアドレス割り当て、TCP（MSS とウィンドウスケール、64 KiB〜2 MiB の送信リング、再送、ゼロウィンドウ probe）、UDP フロー（256 本、60 秒で失効）、A レコードだけの DNS。ゴルーチンと sync.Cond の代わりに、接続ごとに読み書き 2 本の非同期タスクと `SemaphoreSlim` の合図を使う。フレームのプールはしない。名前の規則は「ゲストに返したアドレス」を覚えて判定する点も同じ。ゲストは起動時に base initramfs の DHCP で eth0 を設定する。`Connect` フックは `EgressBackend` が規則と `Permit` の判定のあとに呼び、返った `Stream` を `StreamConn` で包む（片側クローズは `NetworkStream`・`GuestConnection`・`PipeConnection` にだけ伝える。go-linux は `net.Conn` の `CloseWrite` を持つものに伝える） |
| ホストとのファイル共有 | vsock 564 上の 9P2000.L サーバー（msize 128 KiB、fid 65,536・開いたファイル 1,024 まで、所有者は uid/gid 1000）。`os.Root` でホストのディレクトリに閉じ込め、inode 番号とリンク数はホストのもの。起動後にゲストの root が `kwbox 9p fsN <path> [ro]` でマウントする | 同じサーバーの移植（`P9Server.cs`）。接続ごとに専用スレッドで応答する。`HostDirFs.cs` は `os.Root` の代わりにパスを 1 要素ずつたどって symlink を拒否し、Linux では開いたファイルを `/proc/self/fd` で確かめる。.NET に inode 番号の API がないので qid はパスのハッシュ、リンク数は 1。rename と hard link は libc を P/Invoke。マウントは最初の `StartProcessAsync` の前に 1 度だけ行う |
| ホストのプログラム | 埋め込みのゲスト用ヘルパー（`internal/hostprog/guest`、arm64 の Go バイナリ）を `/usr/lib/go-linux/hostprog` に置き、binfmt_misc（`M` で先頭の `\x7fgo-linux-program\n` を照合、`PF` フラグ）に登録する。プログラムのファイルはその印とパスだけ。実行されるとヘルパーが vsock 1019 でホストへつなぎ、Start（ファイル、pid、uid、引数、環境変数）を送ったあと、ホストの要求（openat、read、spawn、dial など。u32 op・id・長さの枠）をそのプロセスとして実行して返事を返す。Exit で終わる | 同じヘルパーを `scripts/gen-kernel.sh` が go-linux の固定コミットから SHA-256 を確かめて取得し、埋め込みリソースにする（ゲストのユーザーランドは同じ arm64）。置き場所は `/usr/lib/cs-linux/hostprog`、規則名は `cs-linux`。ホスト側（`HostProgramWire.cs`）は `internal/hostprog` と `wire` の移植で、返事は受信スレッドが id ごとの `TaskCompletionSource` に渡す。`GuestFile` は `Stream`。インストールはマウントの後、起動直後に始まり、最初の `StartProcessAsync` はその完了を待つ。接続が切れる（プロセスが kill される）と `Run` の `CancellationToken` が取り消される。例外で終わったプログラムは 126 で終了し、メッセージを stderr に出す |
| ファイルのコピー | 埋め込みのゲスト用ヘルパー（Go の arm64 バイナリ）を入れ、その `copy` 役を session で実行する | ゲストの busybox `tar` と `cat` を session で実行する（ヘルパー不要） |
| pty | session の OPEN で窓の大きさと TERM を渡す。RESIZE フレーム | 同じ。CLI はホストの stdin が尽きたら Ctrl-D を送る |
| 実行の上限 | `Limits.ExecTimeout`、`MaxExecOutputBytes`（超えたら切断） | `ExecTimeout`、`MaxExecOutputBytes`（超えたら KILL を送り、出力は読み捨てる） |
| スナップショット | IRQ でカーネルを停止させ、空きページ表を受け取って使用中のページだけ保存する。復元は新しいインスタンスに書き戻して `kw_resume` から再開する | 同じ方式。IRQ 8（スナップショット）と 11（キャッシュ破棄）を上げ、カーネルがタスクを止めて呼ぶ `wasm_snapshot_point` で、空きページ表に載らずゼロでもない 4 KiB ページを連続区間ごとにコピーする。先にセッションの vsock 接続を切っておく。復元はカーネルイメージ領域を消してから区間を書き戻し、`wasm_host_irqs` を消し、vsock の準備完了状態と単調時計のずれを戻して `kw_resume` に入る。ファイルは「マジック + JSON ヘッダー + 区間」の独自形式で、カーネルの SHA-256（生成時に埋め込む）とイメージ（サイズと先頭 64 KiB の SHA-256）を照合する。メモリサイズとネットワークデバイスの有無は保存時のまま。マウントとホストプログラムは `umount -l`/`rm -f` で保存時のものを外してから新しい設定で付け直す |
| OCI イメージ | レジストリクライアント。レイヤー（tar、gzip、自前の zstd デコーダ）を `internal/rootfs` で重ね（whiteout、opaque、hard link、symlink をたどる親ディレクトリ、xattr）、`internal/erofs` で非圧縮の EROFS（4 KiB ブロック、末尾のはみ出しは inode に inline）に書き、設定を末尾に付けてキャッシュ（`<digest>.6.erofs`）。起動後、ゲストの root が `/dev/wda` を erofs として overlay（変更は tmpfs）の下にマウントし、`/dev`・`/sys`・resolv.conf・hostname を用意して、ゲスト用ヘルパーの `init` で PID 名前空間を作る。プログラムは `enter ROOT USER DIR N ENV... ARGS...` で起動する | `Oci/Erofs.cs`・`Oci/RootFs.cs`・`Oci/OciImage.cs` が `internal/erofs`・`internal/rootfs`・`oci` の移植。tar は `System.Formats.Tar`、zstd は .NET 11 の `ZstandardStream`、JSON はソース生成。tar 形式のイメージは各ファイルのオフセットを覚えて部分ストリームで読む。ゲスト側は同じヘルパーの `init`/`enter` を使う（ルートは `/run/cs-linux/root`）。ファイル操作 API はイメージにツールがなくても動くよう、ベースの `/bin` を `/run/cs-linux/bin` に bind して `chroot ROOT /run/cs-linux/bin/sh` で BusyBox を使う（go-linux はヘルパー経由）。マウントとプログラムのファイルはルートの下に置く。go-linux の `rootfs` で同じレイヤーから作ったイメージとバイト比較して一致を確認した |
| レジストリ | Distribution API を `net/http` で GET。401 の `WWW-Authenticate: Bearer` から realm・service・scope を読みトークンを取得（Basic でユーザー名とパスワード）。index から linux/arm64 の manifest を選び、manifest の digest をキャッシュのキーにする。blob は読みながら SHA-256 を確かめる。localhost と 127.0.0.1 は http。参照は `references/<sha256(完全な参照)>.json` に記録 | `Oci/Registry.cs` が移植。`HttpClient.Send`（同期）をタスク上で使い、レイヤーを読みながら変換する（`ResponseHeadersRead`）。リダイレクト先には Authorization を送らない（.NET の既定）。参照の解釈も同じ（Docker Hub、`library/`、`@sha256:`）だが、空の名前は拒否する。参照の記録は同じ形式 |
| docker 風 CLI | `cmd/golinux` のサブコマンド。`run` は Ctrl-C で `StopSignal` を送り 10 秒待って KILL、終わったら `KillImagePrograms`（ゲスト用ヘルパーの `killall ROOT` が init の `ROOT.sock` に頼む） | `src/CsLinux.Cli/Program.cs` が同じ動き。`run` は既存のオプション解析を使い、最初の非オプション引数をイメージとする。`KillImageProgramsAsync` は同じヘルパーの `killall /run/cs-linux/root` を root で実行する。停止シグナルの名前は `ImageConfig.StopSignalName` |
| ディストリビューションのイメージ | `Image`（`io.ReaderAt` と `Size`）を最初のディスクにする。ベースの initramfs が kwroot ラベルのボリュームを探し、kw レイヤーと重ねた overlay（変更は tmpfs）に pivot_root してディストリビューションの init を実行する。セッションサービスはその init が起動する | 同じ。`MachineImage` を抽象基底にして、`DistroImage`（ファイルハンドルを 1 つ開き、マシンごとに `RandomAccess` で位置指定読み出しするストリームを渡す）と `OciImage` が継承する。イメージの root に入る処理（`enter` など）は `OciImage` のときだけ。テストは BusyBox と inittab（`kwbox tty serve`）だけの erofs を `RootFsTree` で作って起動する |
| 複数マシンのネットワーク | `Network`：メンバーを名前で持ち、198.18.0.0/15 からアドレスを順に割り当てる。各マシンの netstack のバックエンドを包み、DNS はメンバーの名前とエイリアスを先に答え、そのアドレスへの TCP は相手の `vm.Dial`（ゲストのループバックへ）か、このプロセスのサーバー（`net.Pipe` の組）へつなぐ。UDP は拒否。メンバーのホスト名を名前にする（`hostname`） | `MachineNetwork.cs` が移植。起動後の準備で `hostname NAME` を実行する。`MachineNetwork.Backend` が `INetBackend` を包む。相手のマシンへは `DialAsync`（相手のゲストの nc）、このプロセスのサーバーへは `System.IO.Pipelines` の `Pipe` 2 本で作る `PipeConnection`（片側の `ShutdownWrite` ができる） |
| Docker Engine API | `engine` パッケージ：`net/http` の `ServeMux` でルーティングし、attach と exec は `http.Hijacker` で接続を乗っ取る（`Upgrade: tcp` なら 101）。コンテナは 1 台のマシン、出力は 16 MiB までチャンクで保持（実行ごとの番号で restart 後の follow を区別）、多重化ストリームのヘッダ（u8 ストリーム、u32 長さ）。`docker cp` は `vm.FS` と `CopyTo`/`CopyFrom`、ネットワークは `linux.Network` に join | `src/CsLinux.Core/Engine/` が移植。接続の乗っ取りのため HTTP/1.1 を自前で処理する（`Engine/Http.cs`：Content-Length と chunked の本文、keep-alive、chunked の応答）。Kestrel は `Upgrade` ヘッダのない乗っ取りができないため使わない。JSON は `System.Text.Json.Nodes` で組み立てる（AOT 対応）。コンテナの状態は `SemaphoreSlim` で守り、待ち合わせは `TaskCompletionSource`。`docker cp` は `StatAsync`/`ReadLinkAsync` と `CopyToAsync`/`CopyFromAsync`。ネットワークは `MachineNetwork` に join（起動時は Disconnected、start で Connect、終了で Disconnect） |
| ゲスト用 JIT | RegionJIT：kwemu が出す wasm をホストが arm64 にコンパイル。BasicBlockJIT：ゲストの arm64 ブロックをホストの arm64 に変換 | RegionJIT と BasicBlockJIT の 2 つ。RegionJIT：`Jit/JitModule.cs`（go-linux の `wasm.go` の移植：整数だけの部分集合を検証）→ `Jit/JitCompiler.cs`（wasm → IL の 1 パスのコンパイラ。`local.get` と定数は使う所まで遅らせ、結果は IL の評価スタックに残し、制御の境界でだけ高さ・型ごとの IL ローカルに移す）。.NET の JIT がスレッドプールでネイティブコードにする（拒否するかどうかは IL にする時点で決めて kwemu に返す。コードができるまでスロットには kwemu のスタブを置き、kwemu はその領域を最初から解釈実行する。できた後の最初の呼び出しでコードをスロットに入れる。テーブルを書くのはゲストのスレッドだけ）。パーサの命令配列は使い回し、大きなオブジェクトのヒープ（そのコレクションは全スレッドを止める）に置かない。`DynamicMethod` を `JitCode` に閉じたデリゲートにし、その関数ポインタ（`Delegate._methodPtr`）をテーブルに直接入れるのでトランポリンを通らない（起動時に 1 回試し、だめなら静的なトランポリン）。メモリの先頭アドレスは `[NoInlining]` の恒等関数を通したローカルに置き、.NET が 64 ビット定数を何度も作り直さないようにする |
| BasicBlockJIT | `internal/translate`：基本ブロック（最大 64 命令、4 回実行で変換）を arm64 の機械語に。レジスタは機械のレジスタ、ソフトウェア TLB、ジャンプキャッシュ（タグは pc ^ エポック）でブロックをつなぐ。変換しない命令は kwemu がストアの前で区切って実行 | `Jit/Block/`：`A64.cs` で命令をデコードし、`BlockEmitter.cs` が 1 ブロックと、同じページにあってそこから分岐・呼び出しの戻りで行ける実行回数の多いブロック（最大 32 ブロック・512 命令）を 1 つの `DynamicMethod`（リージョン）にする。リージョン内の分岐は IL の分岐、ループはメソッド内で回り、RET などの間接分岐も行き先がリージョン内の戻り先なら中で続ける。ゲストのレジスタはリージョンでよく使う 8 個を IL のローカルに置き、他は状態のメモリを直接読み書きする（メソッド間の移動で動かすレジスタを減らす）。NZCV は (種類, a, b) で遅延評価しブロック間も持ち越す。出口は理由を返す出口とジャンプキャッシュに続く出口に分け、割り込みの確認はせず実行の予算（ブロックごとに命令数を引く）で長さを抑える。ROR は `BitOperations.RotateRight`。ロード・ストアは 2 ウェイのソフトウェア TLB（4096 セット）を IL で引き（1 つめが外れたら 2 つめも IL で見る。スタックとデータのページが同じセットで交互に使われる場合に効く）、両方外れたら `BlockCpu.Miss` がページテーブルを引く（コードのページには書き込みの TLB エントリを作らない）。ブロックの出口は `tail. calli` でジャンプキャッシュ（アンマネージド、64K エントリ、{タグ, コード, ページのセル}）の次のブロックへ。整数・ビット操作・分岐・ロード/ストア（ペア・SIMD レジスタ含む）・一部の SIMD（`dup`・`movi`・`umov`・`ins`・論理演算・`cmeq`・`fmov`）・`mrs tpidr_el0`/`nzcv`・`dc zva` を変換し、浮動小数点などは kwemu。16 回実行で変換し、コンパイルはスレッドプール（最大 4 スレッド、待たされた回数の多いものを優先）。排他ロード・ストアは、間がレジスタの計算と条件分岐だけで 1 つのブロックに収まり、やり直せる（間で読むレジスタを書き換えない）ときだけ変換し、ストアができないときはロードから kwemu にやり直させる（kwemu のモニタとずれて無限ループにならないように） |
| BasicBlockJIT の無効化 | `kw_set_pgd`・`kw_flush_tlb_all` でエポックを進めジャンプキャッシュを空に。`kw_flush_tlb_range` はそのページのブロックのエントリを消す。コードのページはハッシュで変更を確かめる | `kw_set_pgd`・`kw_flush_tlb_all` は世代を進めるだけで、ジャンプキャッシュのエントリはページごとのセル（アンマネージド）の世代が今の世代と同じ間だけ有効（IL で比べる）。ページの最初のブロックがディスパッチャを通るときにページテーブルを引き直して内容を確かめ、セルを今の世代にする。こうするとプロセスごとに 1 回しか実行されないコードでもページ単位でつながる（/bin/true 300 回が 335 → 232 ms）。`kw_flush_tlb_range` はそのページがまだ同じ物理ページを指していればそのまま（アクセスフラグの設定ごとのフラッシュで捨てない）。コードのページの内容は保存したコピーと比べる |
| JIT したコードの安全性 | 機械語を検証（メモリアクセス・分岐先・命令の種類・Go に戻るまでの時間） | IL なので分岐先と命令は .NET が保証。メモリが 4 GiB 以下で後ろに 4 GiB のガード領域があるときは、アドレスを 32 ビットに切り詰めて足す（wasm32 の実装と同じ考え方）ので予約の外には出られず、`offset + size` がメモリに収まるアクセスは確認しない。それ以外はメモリの末尾と比べる（1 GiB 未満のオフセットはアドレスだけ比べ、同じローカルのアドレスはラベルまで 1 回だけ）。ループは 65536 回ごとにマシンが止まったか確かめ、止まっていれば巻き戻す |
| JIT の対象外 | 浮動小数点などを含むモジュールは拒否（kwemu が解釈実行） | 同じ。加えて、.NET が最適化しなくなる大きさ（IL 6 万バイト・2 万命令・2000 ブロック）に近いモジュールも拒否する。MinOpts のコードはインタプリタ（ReadyToRun）より遅いため |
| JIT の性能測定 | `guest_bench_test.go` の `BenchmarkGuest`（`b.Loop()` で同じマシンを繰り返す）。JIT の倍率は arm64 の値 | `bench/CsLinux.Bench`：同じ 6 つのスクリプトを 1 つのマシンで、速くならなくなるまでウォームアップしてから測る。1 回ごとの .NET の JIT 時間（`JitInfo.GetCompilationTime`）、GC の回数、JIT の統計も出す。kwemu は定常状態でも 1 回あたり数個〜20 個ほどの領域を作り直し、その形はほぼすべて違う（381 個中 359 種類）ので、形でキャッシュしても再利用されない |
| JIT とスナップショット | JIT のコードは保存しない | 同じ。復元したマシンのテーブルはスタブに戻り、kwemu はスタブに当たったスロットを解釈実行・再コンパイルする |
| ホスト側コードの最適化 | Go コンパイラ（gcasm でアセンブリとして同梱） | ReadyToRun または NativeAOT。JIT だけだと巨大メソッドが MinOpts になり約 1.6 倍遅い |
