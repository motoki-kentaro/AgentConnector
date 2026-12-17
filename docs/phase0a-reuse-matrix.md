# Phase 0A　再利用マトリクス

2026-12-16。判断案。番号・固定ソース・権利条件は[調査台帳](phase0a-oss-survey.md)。DIRECTは小さな独立処理の候補に限る。LIBRARYは公開API利用、ADAPTは変更を伴う移植、REFERENCEは読解のみ。REPLACE・REJECT・UNKNOWNは台帳の製品評価を参照。

|機能領域|再利用候補|判定|根拠|残存開発|リスク|
|---|---|---|---|---|---|
|Windowsサービス|13 windows-service|LIBRARY|ServiceManagerと3の利用例|停止・回復・SID|権限残存|
|Service／Tray IPC|0 RpcManager|REFERENCE|gRPC over Pipe|接続双方の識別と世代|広いACL|
|電源操作|3 win.rs、Windows bindings|REFERENCE|suspendと権限処理|非強制・結果台帳|強制フラグ混入|
|PC状態取得|3 boot_time_iso|ADAPT|経過時間から推算|WTS・時刻品質|時計補正|
|登録アプリ起動|0 StoredCommands|REFERENCE|種別管理|署名・固定引数・Tray実行|設定差替え|
|トースト通知|0 NotificationManager、14 ToastPresenter|REFERENCE|通知API|文字のみ・頻度制限|偽装|
|音量制御|0 AudioManager|REFERENCE|endpoint scalar|COMと既定変更監視|別出力|
|MCP|11または12|LIBRARY|HTTP実装|スキーマ・互換性|版差|
|認証・認可|Memocampus HTTP|ADAPT|単一Bearerと再照合|主体別権限・失効|読取用の信頼範囲|
|Gateway／Node|1 relay、Tunnel routes|REFERENCE|固定経路|署名対象・委任・Node検証|誤配送|
|Cloudflare中継|Tunnel gateway.ts|ADAPT|Access JWTと上流分離|状態変更契約|作業中・クラウド依存|
|QRペアリング|1 QrParser、pairing_consume|ADAPT|期限・使用済み|端末鍵束縛・承認|撮影流出|
|LAN内PC探索|Android NsdManager|LIBRARY|[NSD](https://developer.android.com/develop/connectivity/wifi/use-nsd)|再同定・複数NIC|偽広告|
|Wake on LAN|1 magic_packet|DIRECT|[純粋なMAC→バイト列](https://github.com/unupunct/LAN-Wake-Manager/blob/c9ea7f0af13e497b29e9172b614db208ec0e6ea2/crates/lwm-core/src/wol.rs)|将来Rust側のみ。Androidは移植|送信≠起動|
|Androidクライアント|1 ControllerStore|ADAPT|Keystore暗号化|端末別失効・復旧|バックアップ不整合|
|タスクトレイ|Memocampus ui/settings|ADAPT|Win32と原子的保存|権限表示・IPC|過去の管理責務|
|インストーラ|Memocampus Inno、2 Installer|ADAPT|配布とSCM分離|更新・ロールバック|孤児サービス|
|CI・試験基盤|Memocampus peImports|DIRECT|PE解析|対象EXE・禁止リスト・負例|遅延ロード等|

## 自社ソースの証拠

パスはローカル固定Gitオブジェクト基準。公開URLは推定しない。両者とも既存の変更は触れていない。Gitのグローバルignore読取警告があり未追跡全件の完全性は保証しない。

### [Memocampus](file:///C:/works/Memocampus)　Rust、MIT

docs/v0.2.0-release、741aade766a671076890edd530beab3f7877f525、2026-12-14。v0.1.0・v0.2.0タグあり。LICENSES配下にApache-2.0・OpenSSL・SQLCipherの個別表記。VaultやNative Hostは依存に含めない。

- mcp-server/src/http.rs:96,227–285,361–370 はparse_allowed_host、host_is_allowed、authorized、handle、rmcp StreamableHttpService。loopback、パスとquery制限、Origin存在時拒否、Authorization重複拒否、token.matchesとis_current。ブラウザ直結とは両立しにくい。1トークンで全変更を許す契約には拡張しない。mcp-server/tests/http_mcp.rs の複数インスタンス・ポート衝突・別起動プロセスを停止しない試験とhttp.rs:481のHost負例を移植候補とする。Tray終了でMCPも止める試験は今回の自動起動要件と逆。
- tray/src/ui.rs のShell_NotifyIconW、dialog.rs・dialog_model.rsの設定UI、settings.rs:490–551のload/save/write_temp（同一ディレクトリ、flushとrename）を切り出す。設定整合性と変更権限は別。サービスの許可台帳は保護ディレクトリに置き、一般ユーザーの表示設定と分離。
- installer/memocampus.iss、build.ps1:103–108、verify-dist.ps1:138–140,232、各.cargo/config.tomlとscripts/pe-imports.mjs のpeImports・forbiddenRuntime。x86_64 MSVC静的CRTの構成検査と実ファイル検査を併用。.github/workflows/ci.yml、windows-dist.ymlあり。Nodeを検査環境に限り、製品名・署名・インストール先・サービス固有試験を置換。実ビルドは未確認。

### [MemocampusTunnel](file:///F:/works/MemocampusTunnel)　Workers、TypeScript / JavaScript

main、37244bf92c483e78d01cdef9d28274487ce01f21、2026-12-15。タグ・ルートLICENSEは確認できず権利はUNKNOWN。.github/workflows/ci.yml、tests/integration、tests/unitあり。**調査中にも作業ツリーが変化**。以下の3層を混同しない。

1. HEADのsrc/index.tsはGET /healthと404。poc/oauth-provider/ledger.mjs のAuthorizationLedger.fetchにはrevoke_access、トークンハッシュ照合、revoke、code-gate.mjsにはAuthorizationCodeGateがある。poc/remote-vpc/worker.mjsはbinding.fetch。これらは試作。HEADのdocs/ARCHITECTURE.mdは設計時の記録で、公開承認や取消の本番保証には使えない。
2. 作業中のsrc/index.tsとpocは後の観察で削除扱い。未追跡src/gateway.tsの初回SHA256 C96D9AF5C69E08FAE884168866B9AF129028DF95497338B55F147F30A0A23CEA は2経路固定、同一Bearerを拒否。authenticatedがAccess JWTのissuer・単一aud・署名・時刻等を検査。readRpcが読み込み上限、重複キー、メソッド・ツール許可表とヘッダ整合を確認。forwardがPOST限定、Origin・セッション・圧縮を拒否し、上流Bearerを再構成、手動リダイレクト扱い。外部Bearerの直接検証と区別する。
3. 再観察SHA256 711CA8BBF9B9E0901B9C0D0C50037BF469BC4097D417291EFA29E08BE0DA76F7 ではroutes、authenticated、readRpc、forwardと経路別binding/host/bearerを確認。作業中の設計書はAccess Managed OAuth → Worker → VPC Service → [Tunnel](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/) → ローカルMCP。全経路検証失敗503、未知パス404、既定宛先なしを規定。全分岐と初回版の同等性は未確認。DO台帳の現行利用や実運用経路は確認していない。

**転用条件**　経路を選べること、外部公開を許可されたこと、当該操作が今も許可されていることを分ける。ローカルで公開先・主体・操作・期限を承認し、失効世代を実行直前にも検査する。Workerから固定Bearerのみを渡すと依頼主体が失われる。Node向け署名付き委任とローカル拒否を必須候補にする。公開承認欠落・台帳停止・経路曖昧時は副作用ゼロ。Cloudflare障害時の外部経路停止は許容し、宅内の独立した認可は維持する。

## 保守負担

Rust本体にC#の操作モジュールや別製品のMQTT層を同梱するとランタイム、更新、権限、障害監視が増える。Windows実装は原則一言語とし、Workers・Androidとはスキーマと拒否テストベクトルを共有する。MIT表記も含め固定版ごとに著作権表示、依存・例外、製品ライセンスをPOが確認するまで転載は保留。
