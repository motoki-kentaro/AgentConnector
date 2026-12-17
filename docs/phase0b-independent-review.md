# Phase 0B　限定独立レビュー報告書

- 作成日：2026-12-16 JST
- レビュー対象：`docs/phase0a-oss-survey.md`、`docs/phase0a-reuse-matrix.md`、`docs/phase0a-technology-assessment.md`、`docs/phase0a-next-steps.md`（以下「0A報告」）
- レビュー方式：静的・独立確認。Codexの総合判定（PASS WITH NOTES）は前提にせず、技術選定と再利用判断の根拠になっている箇所から優先して一次資料で照合した。
- 本書は判断材料の提示であり、技術選定の確定、PoC・製品実装の開始承認を意味しない。

---

## 1. 総合判定

**PASS WITH NOTES**

0A報告の事実記述は、確認した範囲では高い精度で一次資料と一致した。具体的には、公開OSS 11件のリポジトリ同一性・固定コミット・ライセンス分類・参照ファイル、MCP 2026-07-28仕様の公開状態とセッション廃止、両公式SDKの対応、Microsoft文書上の権限要件、自社リポジトリの確定コミットを照合した。HASS.Agent等の先行実装を無条件に安全と扱っていない点も確認した。CRITICALに当たる誤りは見つからなかった。

一方で、Phase 0Cへ進む前にPOと設計統括が扱うべき事項が2件ある（HIGH）。

1. **Phase 1スコープ前提の不整合（F-01）**：0A報告はCloudflare Tunnel経由の外部Streamable HTTPを「Phase 1の既決事項」として扱っている。一方、本0B指示書はCloudflare外部接続を後続フェーズとしている。認証方式、Tunnel資産の扱い、PoC構成に直結する。
2. **状態変更操作の実行契約が一律で過剰（F-02）**：0A報告は、すべての変更操作にクライアント供給の操作ID、永続予約台帳、受理→猶予→実行の非同期化を求めている。操作ごとの冪等性と危険度の差を反映しておらず、MCPクライアントの実態とも噛み合わない可能性がある。

このほか、MEDIUMの指摘が8件ある。主なものは、未ログオン時の電源操作に関するMicrosoft文書上の注意点の見落とし、サービス特権の最小化（`SERVICE_REQUIRED_PRIVILEGES_INFO`）の未検討、MemocampusTunnelの評価が未追跡ファイルに依拠していた点である。いずれもPhase 0Cでの検討やPoC計画の修正で対処でき、0A報告の結論全体を覆すものではない。

---

## 2. レビュー範囲

### 2.1 独立確認したもの

|区分|確認内容|方法|
|---|---|---|
|公開OSS台帳|番号0〜6、10〜14の計11件。リポジトリ実在、archived、既定枝、固定SHAの存在とcommitter日、API上のライセンス分類|GitHub API|
|参照ソース|LAN Wake Manager（service.rs、wol.rs、relay.rs、db.rs、api.rs、Cargo.toml、LICENSE）、HASS.Agent（RpcManager.cs、AuthExtensions.cs、NotificationManager.cs、AudioManager.cs、WinformsSleepCommand.cs、StoredCommands.cs、InstallerScript-Service.iss、Program.cs）、WinMCP（PlatformPaths.cs、Installer.cs、ServiceHost.cs、ModuleScopedMcpFilter.cs、Auth配下一覧）、HA PC Agent（install.rs、service.rs、win.rs、Cargo.toml）、windows-service-rs（Cargo.toml）、rust-sdk（LICENSE、rmcp Cargo、tower.rs）、csharp-sdk（LICENSE、HttpMcpServerBuilderExtensions.cs、McpProtocolVersions.cs、stateless.md）|固定コミットのraw取得と静的読解|
|MCP仕様|modelcontextprotocol/modelcontextprotocolの仕様ディレクトリ、Releases、2026-07-28のchangelog、streamable-http、authorization、discover。0A報告が引用したURLの到達性|GitHub API、HTTPステータス確認|
|SDKリリース|rmcp-v3.15.0、csharp-sdk v2.4.1の各タグで2026-07-28対応の有無|タグ固定のraw取得|
|Microsoft文書|LocalService、NetworkService、Interactive Services、SERVICE_SID_INFO、SERVICE_REQUIRED_PRIVILEGES_INFO、InitiateSystemShutdownExW、SetSuspendState、LockWorkStation、WTSQueryUserToken、GetNamedPipeClient/ServerProcessId|MicrosoftDocs公式リポジトリ（win32、sdk-api）の原稿|
|実行基盤の版|.NETリリース索引、Rust最新リリース|公式索引、GitHub API|
|自社資産|Memocampus 741aade（tracked fileの存在、http.rsの該当関数、rmcpの版、LICENSE、タグとの関係）。MemocampusTunnel 37244bfと、その後の確定コミット6ba48b7（tracked fileの一覧、src/gateway.tsの内容とハッシュ）|読み取り専用のgitオブジェクト参照のみ|

### 2.2 確認していないもの

- 番号7（Windows-MCP）、8（PowerToys）、9（kdeconnect-android）、5（MeshCentral）、4（WinBridgeAgent）のソース内容。リポジトリ実在の確認は4だけ行った。いずれもREFERENCEまたはREJECTであり、技術選定への影響が小さいため優先度を下げた。
- 番号10（home-assistant/core）のmcp_server実装の詳細。
- Unified Remote。
- 各MCPクライアント（Claude Code、Codex、ChatGPT、Muse）の実際の対応プロトコル版。
- ライセンスの法的判断。0A報告の方針どおりPOに委ねる。
- 作業ツリー、未追跡ファイル、ビルド成否、実行時挙動。

---

## 3. R1〜R12 個別判定

判定は次の3種とする。**妥当**＝0A報告の記述・判断を支持する。**妥当（注記あり）**＝骨子は支持するが補正が必要。**要修正**＝Phase 0Cの前提として見直しが必要。

|項目|判定|要旨|関連指摘|
|---|---|---|---|
|R1 調査根拠の正確性|妥当（注記あり）|確認した11件のリポジトリ・SHA・日付・ライセンス分類・参照ファイルはすべて一致。ソース記述もほぼ正確。誤りは仕様の要約に小さな不正確さが2点、引用リンク1点、MemocampusTunnelの未追跡版に基づく記述1点|F-06、F-11〜F-13、F-18|
|R2 OSS再利用判定|妥当（注記あり）|REFERENCE判定（HASS.Agent、WinMCP、HA PC Agent）とLIBRARY判定（windows-service、両SDK）は妥当。LAN Wake Managerの「ADAPT」とWoLの「DIRECT」はPhase 1の範囲外で、独自実装と同等以下の規模|F-14|
|R3 Windowsサービスの成立性|妥当（注記あり）|LocalServiceがSE_SHUTDOWN_NAMEを無効状態で保持すること、WTSQueryUserTokenがLocalSystemとSE_TCB_NAMEを要求することは公式文書で確認。成立を断定せず見込みとした表現も適切。未ログオン時の終了要求に関する公式の注意書きと、特権最小化の手段が未反映|F-03、F-04、F-05|
|R4 Service／Tray間の権限境界|妥当|Session 0分離、Pipe ACL、双方向の確認、PID再利用、偽装解除、RDP既定除外、高速ユーザー切り替え、ロック、サインアウト、別ユーザーへのフォールバック禁止まで網羅的。HASS.AgentのWorldSid ACLを「コピーしない」と明記。サービスがLocalSystemで登録されている点は追記が望ましい|F-07|
|R5 MCP SDK・仕様|妥当（注記あり）|2026-07-28仕様は正式公開済みで、`latest`もこの版を指す。セッション廃止（SEP-2567）とinitialize廃止（SEP-2575）を確認。両SDKの最新安定版は旧版と新版を両方扱える。server/discoverとHost検証の記述に不正確さがあり、rmcpの既定設定（Origin検証無効）への言及が不足|F-05、F-08、F-11、F-12、F-19|
|R6 状態変更操作の実行契約|要修正|個々の論点の抽出（送信≠受信、unknown保持、自動再実行禁止）は正しい。ただし全操作に一律の永続台帳とクライアント操作IDを要求する点が過剰で、成功条件もこれに依存している|F-02|
|R7 Memocampus資産|妥当（注記あり）|ファイルと関数は実在し記述も一致。読取専用・単一Bearerの限界も認識している。ただしrmcpが3.7.0に固定されている点と、Host/Origin検証の多くが現行SDKの設定で代替できる点が未評価|F-08|
|R8 MemocampusTunnel資産|妥当（注記あり）|3層（HEAD、作業中、再観察）を区別しており、転用条件も適切。ただし判断の一部が未追跡ファイルに依拠していた。その後の確定コミット6ba48b7は再観察版と同一ハッシュだが、初回観察で述べた「ツール許可表」は確定版に存在しない|F-06|
|R9 技術スタック|妥当（注記あり）|版情報は正確（Rust 1.100.1、.NET 11.0.1／10.0.16、9系EOL）。Rustを第一候補とする根拠は自社資産の再利用に偏っている。Tray側（COM音量、WinRT通知、GUI）でのC#の優位は定性的にしか扱われていない。Phase 0Cの判断材料としては足りる|F-16、F-17|
|R10 スコープ・規模|要修正|Phase 1の範囲を超える設計要求が随所で同列に並んでいる（Gateway委任、Node再送台帳、監査改竄検出、アプリ起動の多重検査）。加えてCloudflareの位置付けが指示書と食い違う|F-01、F-09、F-15|
|R11 既存製品による代替|妥当|HA必須を許容しない限り独自開発（SDKと既存部品を利用）とする判断を支持する。HA＋HASS.Agent案はサービスがLocalSystemで登録されるなどリスクが大きい。LAN Wake ManagerとWinMCPは基盤として不適|F-07|
|R12 PoC計画|要修正|P0-B、P0-C、P1-Gは妥当。P0-Aは机上評価で足りる。P0-Dは前提の見直しが必要。P2-Hは延期すべき。未ログオン時の電源操作、特権最小化、Modern Standbyを追加すべき|§9|

---

## 4. Phase 0Aの正確性に関する指摘

### 4.1 確認できた事実（独立確認済み）

- **台帳**：番号0、1、2、3、4、6、10、11、12、13、14のリポジトリ名、archived=false、既定枝、固定SHA、committer日、APIライセンス分類（MIT、Apache-2.0、GPL-3.0、NOASSERTION）がすべて一致した。
- **LAN Wake Manager**：`service.rs`は`AutoStart`かつ`account_name: None, // LocalSystem`（72行）。`wol.rs`の`magic_packet`は依存のない13行の純粋関数。`db.rs`の`pairing_consume`はトランザクション内で期限・usedを読んで使用済みにする（389〜395行）。
- **HASS.Agent**：`RpcManager.cs`はWorldSidにReadWrite、SYSTEMにFullControlを付与（21〜24行）。`AuthExtensions.CheckAuthId`は`emptyAllowed`で保存IDが空の場合の許可分岐を持つ。
- **WinMCP**：`NT SERVICE\WinMcp`。管理者チェックあり。`sc failure reset= 60 actions= restart/5000×3`。受信ファイアウォール規則を追加。Kestrelは`IPAddress.Any`、80番は空いていれば条件付きでListen。Auth配下に`NoneValidator`、`DemoValidator`、`OidcValidator`がある。
- **HA PC Agent**：`account_name: None // LocalSystem`。`shutdown.exe /s|/r /f /t 0`。`SetSuspendState(false,false,false)`。`WTSQueryUserToken`＋`CreateProcessAsUserW`。
- **windows-service-rs**：Cargo上は`MIT OR Apache-2.0`、GitHub APIの分類はApache-2.0のみ。0A報告の「APIの単一分類に注意」は正確。
- **両MCP SDKのLICENSE**：MITからApache-2.0への移行文言と、同意未取得の寄与はMITに残る旨の記載を確認。
- **版情報**：Rust 1.100.1（2026-11-27）。.NET 11.0.1（STS）、10.0.16（LTS）、9.0.23（EOL 2026-11-10）。rmcp-v3.15.0（2026-12-15）。csharp-sdk v2.4.1（2026-12-04）。

### 4.2 指摘

#### F-11　LOW　「server/discoverは任意」は主体を取り違えている（確認済み）

- **根拠**：2026-07-28のchangelog第3項は「servers MUST implement this RPC」「Clients MAY call it」としている。`server/discover.mdx`64行も「optional for clients」である。
- **影響**：サーバ側で実装不要と読まれるおそれがある。SDKが提供するため実害は小さい。
- **推奨**：「クライアントの呼出しは任意、サーバは実装必須（SDKが提供）」と読み替えてPhase 0Cの資料に反映する。

#### F-12　LOW　「Host完全一致」が仕様要件と並べて記述されている（確認済み）

- **根拠**：streamable-httpの「Security & Endpoint」が規定するのはOriginの検証（MUST、不正時403）、localhostへのバインド（SHOULD）、認証（SHOULD）である。Host検証は仕様のMUSTではなく、rmcpの`allowed_hosts`やMemocampusの実装上の防御である。
- **影響**：仕様要件と設計判断の区別が曖昧になる。Cloudflare Tunnel（cloudflared）経由の場合、ローカルに届くHostヘッダは公開ホスト名かローカル名かが設定に依存し、完全一致の対象値を誤ると全拒否になり得る。
- **推奨**：Host検証は設計判断として残し、許可値を経路ごとに定義する。cloudflared経由の実際のHost値は外部接続フェーズで確認する。

#### F-13　LOW　引用リンク「2026-07-28 ライフサイクル」が存在しないページを指している（確認済み）

- **根拠**：2026-07-28の`basic/`には`lifecycle`ページがなく（authorization、index、patterns、transports、versioning）、該当URLは`basic/versioning`へリダイレクトされる。initializeの廃止に伴う構成変更とみられる。
- **影響**：軽微。ただし「ライフサイクル（initialize）」を前提とした読み違いを誘発しうる。
- **推奨**：versioningページを根拠として参照し直す。

#### F-06　MEDIUM　MemocampusTunnelの評価が未追跡の作業ファイルに依拠している（確認済み）

- **根拠**：再利用表の第2層と第3層は未追跡の`src/gateway.ts`を読んでハッシュを記録している。本レビューで確定コミットのみを確認したところ、Phase 0A報告の作成（2026-12-16 18:21頃）後の**2026-12-16 18:58に`6ba48b7`（feat: finalize configurable multi-instance MCP gateway with managed OAuth）がコミット**されていた。確定版`src/gateway.ts`のSHA256は`711ca8bb…da76f7`で、0A報告の再観察値と一致した。一方、初回観察版（`C96D…`）について記された「メソッド・ツール許可表」は、確定版では**メソッド許可表のみ**だった（`initialize`、`ping`、`tools/list`、`tools/call`、`server/discover`等）。ツール名は「非空の文字列」かどうかしか検査していない（160〜182行）。上流へは経路ごとの固定Bearerを再構成して渡し、Access JWTの`sub`は伝達しない（209行）。ルートにLICENSEはない。
- **影響**：MemocampusTunnelをAgentConnectorに転用した場合、Access policyで認可された主体は経路上の任意のツールを呼べる。依頼主体もローカル側には届かない。0A報告の転用条件（主体喪失、ローカル再認可）はこの性質を正しく予見しているが、根拠となるファイルの版が未確定だった。また、未追跡ファイルの読み取りは本0Bの作業制約と整合しない。
- **推奨**：参照基準をPOまたは設計統括が`6ba48b7`以降で再指定する（0A報告の申し送り6もこれを求めている）。ツール単位の許可と主体別の認可はAgentConnector側で必ず行う前提とする。ライセンス表記の欠如は社内資産として整理する（PO判断）。

---

## 5. 技術選定に関する指摘

#### F-03　MEDIUM　未ログオン時の再起動・シャットダウンを「可」とする根拠が不足している（公式文書の注意点を確認済み、実挙動は未検証）

- **根拠**：`InitiateSystemShutdownExW`の公式文書は「ERROR_NOT_READY can be returned if fast-user switching is enabled but no user is logged on」と記載している。0A報告のAPI表はrestartとshutdownの未ログイン時を「可」としている。高速ユーザー切り替えはWindows 11既定で有効と考えられるが、本レビューでは未検証である。
- **影響**：「未ログイン時の電源操作」という製品要件の中核が、既定構成で失敗する可能性がある。
- **推奨**：P0-Bの必須試験項目に「高速ユーザー切り替え有効・未ログオン状態での終了要求」を追加する。代替API（`InitiateShutdownW`等）を比較候補にする。成立しない場合の縮退（未ログオン時は電源操作不可と`get_capabilities`で表示）もPO判断事項に加える。`ERROR_SHUTDOWN_IN_PROGRESS`はOS側の自然な重複抑止として活用できる（F-02参照）。

#### F-04　MEDIUM　サービス特権の最小化（SERVICE_REQUIRED_PRIVILEGES_INFO）が未検討（公式文書で確認済み、効果は未検証）

- **根拠**：公式文書によれば、LocalServiceは`SE_IMPERSONATE_NAME`（**有効**）、`SE_ASSIGNPRIMARYTOKEN_NAME`、`SE_SHUTDOWN_NAME`（無効）等を持つ。`SERVICE_REQUIRED_PRIVILEGES_INFO`を`ChangeServiceConfig2W`で設定すると、SCMは起動時に不要な特権をプロセストークンから除去する（`SeChangeNotifyPrivilege`は除去されない）。0A報告はサービスSIDと`AdjustTokenPrivileges`の限定的な有効化は論じているが、この機構に触れていない。
- **影響**：LocalServiceであっても`SeImpersonatePrivilege`が残ると、サービスが侵害された場合の権限昇格面が広がる（一般論。本製品での具体的な攻撃経路は未検証）。
- **推奨**：必要特権を`SeShutdownPrivilege`（とSeChangeNotify）に絞る構成をP0-Bの第一候補にする。特権除去後もPipeクライアントの識別（`ImpersonateNamedPipeClient`を識別レベルで使う、トークン照会）が成立するかを同じPoCで確認する。

#### F-05　MEDIUM　HTTPリスナーの公開面：Phase 1はloopback限定を明示すべき（確認済み）

- **根拠**：
  - 仕様は、ローカルで動くサーバは127.0.0.1へバインドすることをSHOULDとしている。外部経路がCloudflare Tunnelであれば、cloudflaredはローカルの上流に接続するため、受信ファイアウォール規則も0.0.0.0へのバインドも不要である。
  - WinMCPは`IPAddress.Any`、条件付きの80番Listen、受信ファイアウォール規則に加え、0A報告に記載のない**CORS `AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()`**（ServiceHost.cs 109〜111行、コメントは「test-server posture」）を持つ。
  - rmcp 3.15.0の`StreamableHttpServerConfig`の既定は`allowed_origins: vec![]`で、**Origin検証は無効**（後方互換のため）である。`legacy_session_mode: true`も既定値になっている。
- **影響**：WinMCPのInstallerやServiceHostを参考にすると不要な公開面を持ち込む。SDKの既定値のままでは、仕様のOrigin MUSTを満たさない。
- **推奨**：Phase 1はloopbackバインドのみとし、受信ファイアウォール規則は追加しない（LAN公開は将来のAndroid対応時に別途判断）。rmcpを使う場合は`enforce_origin_validation`（Memocampusと同じく、Originがあれば拒否）、`allowed_hosts`、`max_request_body_bytes`を明示設定する。セッションの扱い（`legacy_session_mode`）も明示する。

#### F-08　MEDIUM　MemocampusのrmcpはPin=3.7.0で、3.15.0との差が未評価（確認済み）

- **根拠**：Memocampus 741aadeの`mcp-server/Cargo.toml`は`rmcp = "=3.7.0"`で、`NeverSessionManager`を使用している。0A報告はrmcp 3.15.0を候補とし、Memocampusのhttp.rsを移植候補としているが、版差に触れていない。rmcp-v3.15.0はレビュー前日（2026-12-15）のリリースである。なお3.7.0にも`legacy_session_mode`と2026-07-28の記述はあった。
- **影響**：移植の工数見積りと、2026-07-28／旧版の両対応の挙動が、3.7.0の経験からは外挿できない。リリース直後の版は不具合修正が続く可能性がある。
- **推奨**：Phase 0CではSDKを「3系の最新安定版、採用時に固定」とし、特定パッチへの固定はPoC時に行う。Memocampus由来のゲート処理は、SDK設定で代替できない部分（Authorization重複拒否、query拒否、トークン世代照合）に限って移植する。Host/Origin/サイズ上限はSDKの設定を優先する。

#### F-16　LOW　Rust第一候補の根拠がService側の自社資産に偏っている（評価）

- **根拠**：0A報告の技術比較表は、Rustの利点を既存のHTTP拒否試験、Tray、PE検査、Inno工程としている。一方、12操作のうち5操作（lock、launch、通知、音量取得・設定・ミュート）はTray側にある。そこで使うCOM（IAudioEndpointVolume）、WinRT／Windows App SDK通知（非パッケージアプリの登録要件）、GUIについては「差が出たら.NET 10へ」と定性的に扱うにとどまる。「Windows実装は原則一言語」という前提も比較されていない。
- **影響**：Phase 0Cの判断はできるが、Tray側の工数差が後で判明した場合の手戻りが大きい。
- **推奨**：Phase 0Cでは「Service／Trayともに同一言語」を既定にしつつ、比較軸として「通知登録と音量COMの実装量」を明示する。P1-F（Tray操作）を言語比較を兼ねたPoCとして優先度を上げることも検討する。言語を分ける案は保守負担の観点から既定にしないという0A報告の判断は支持する。

#### F-17　INFO　.NET 10 LTSを優先する理由の補足

- **根拠**：公式索引では.NET 11（STS）と10（LTS）のEOLはともに2028-11-14である（STSが24か月に延長されたため）。
- **影響**：「長期運用は10 LTS優先」の根拠はEOL日の差ではなくなっている。
- **推奨**：C#案を採る場合の版選択は、エコシステム（Windows App SDK、MCP SDKの対象フレームワーク）の対応状況で判断する。

#### F-19　INFO　MCP 2026-07-28とセッション廃止は公式に確定している（確認済み）

- 仕様リポジトリのReleasesで`2026-07-28`が2026-07-28に正式版（prerelease=false）として公開されており（RCは2026-05-29）、`/specification/latest`は2026-07-28へ解決される。
- changelog第1項でプロトコルレベルのセッションと`Mcp-Session-Id`の削除（SEP-2567）、第2項でinitializeの削除（SEP-2575）、第9項で`Last-Event-ID`による再開の削除を確認した。第9項には「壊れた応答ストリームの要求は、新しい要求IDで再発行しなければならない」とある。
- `Mcp-Method`と`Mcp-Name`ヘッダは必須化されている（SEP-2243）。
- 認可は仕様上**OPTIONAL**であり、実装する場合はOAuth 2.1リソースサーバとしてRFC 9728の保護リソースメタデータ（MUST）、audience検証（MUST）を求める。
- **rmcp-v3.15.0**と**csharp-sdk v2.4.1**のいずれも2026-07-28と旧版（initialize系）を同一エンドポイントで扱える。C# SDKは既定がStateless、rmcpは既定で`legacy_session_mode: true`。
- **互換性は別問題**：主要クライアントが2026-07-28を送るのか、旧版でinitializeするのかは本レビューでも未確認である。0A報告の「各クライアントで実測するまで互換保証なし」は妥当。Phase 1では両版対応を必須要件とすべきである。

---

## 6. 再利用判定に関する指摘

#### F-14　LOW　Phase 1から見た判定の粒度（評価）

|候補|0A判定|本レビューの評価|
|---|---|---|
|LAN Wake Manager（全体）|ADAPT|**Phase 1ではREFERENCE相当**。サービスはLocalSystem、構成はコントローラ中心で、Phase 1の中心である対話セッション操作を持たない。ADAPTの価値はAndroid、QR、WoLを扱う将来フェーズで生じる|
|1 magic_packet|DIRECT|内容は正しいが、WoLはPhase 1 MCPの対象外（0A報告自身も明記）。13行で、独自実装と同等のコストである。判定は将来フェーズの参考に留める|
|3 boot_time_iso|ADAPT|GetTickCount64から差し引くだけの処理で、移植価値はない。**REFERENCE**で足りる|
|0 RpcManager等 HASS.Agent各系統|REFERENCE|妥当。LocalSystemで動き、ACLが広く、MQTT・HA連携が密結合しているため、コード再利用は独自実装より高コスト|
|2 WinMCP|REFERENCE|妥当。汎用モジュール基盤で、公開面（Any、80番、CORS全許可、NoneValidator）が広い。C# SDK（ModelContextProtocol.AspNetCore 1.2.0）は旧版|
|3 HA PC Agent|REFERENCE|妥当。LocalSystem、強制終了、コマンドライン受け渡しを採らないとした判断も正しい|
|13 windows-service|LIBRARY|妥当。MIT OR Apache-2.0。HA PC AgentとLAN Wake Managerでの利用実績がある|
|11／12 公式SDK|LIBRARY|妥当。ライセンスはMITからApache-2.0への移行途中の混在状態で、0A報告の注意喚起は正確|
|Memocampus peImports|DIRECT|妥当（自社、MIT）|

コードの直接再利用（DIRECT／ADAPT）が独自実装より安くなるのは、**自社資産（Memocampusの配布・CI・PE検査・Tray）と公式ライブラリ**に限られる。外部OSSはすべて読解参考（REFERENCE）で足りる、というのが本レビューの評価である。0A報告の結論とも矛盾しない。

#### R7補足：Memocampus資産

- **再利用が合理的**：Inno、verify-dist、peImports、CIワークフロー（`.github/workflows/ci.yml`、`windows-dist.yml`）、Tray（Win32、`Shell_NotifyIconW`）、設定の原子的保存。いずれもtracked fileとして実在を確認した。
- **SDKで置換すべき**：Host/Originの検証、ボディサイズ上限（F-08）。
- **流用してはならない前提**：「単一Bearerで全ツールを許可」という読取専用サーバの信頼モデル。状態変更サーバでは主体別・操作別の許可が必要である。0A報告もこの点を明記しており、妥当。
- **試験の流用**：Host負例、ポート衝突、別プロセスを停止しない試験は拒否テストベクトルとして有用。Tray終了でMCPも止まる試験は、本製品の要件（サービスはTrayから独立）と逆であり、0A報告の指摘は正しい。

---

## 7. セキュリティ上の指摘

0A報告のセキュリティ評価は全体に保守的で妥当である。Pipeのなりすまし（先取り、PID再利用）、偽装の解除、操作対象セッションの誤認、別ユーザーへのフォールバック禁止、RDPの既定除外、Trayに汎用RPCを置かないことなどを網羅している。以下は補正・追加事項である。

#### F-07　MEDIUM　HASS.Agent SatelliteはLocalSystemで登録されている（確認済み）

- **根拠**：`InstallerScript-Service.iss`は`sc.exe create … binpath= …`を`obj=`の指定なしで実行している（70行）。そのため既定のLocalSystemで動作する。説明文にも「without the requirement of a logged-in user」とある。Pipe ACLはWorldSidにReadWriteを与えており、RPC層の認証は`CheckAuthId`（保存IDが空なら許可する分岐あり）に依存する。
- **影響**：「HA＋HASS.Agent＋MCP」案（R11）を採ると、LocalSystemのサービスと、全ユーザーから到達可能なPipeを各PCに導入することになる。0A報告はACLを特権境界にコピーしないとしているが、代替案として評価する際のリスクにはサービスアカウントを明記すべきである。
- **推奨**：代替案の比較表に「LocalSystem＋Everyone RW Pipe」を明記する。

#### F-05（再掲）　Origin検証の既定無効とWinMCPのCORS全許可

§5参照。

#### 追加の観点（未検証の懸念、PoC対象）

- **特権を除去した場合のPipeクライアント識別**：F-04の構成でクライアントトークンの照会（ログオンSID、SessionId）が可能か。
- **Trayとサービスの起動順序**：サービス未起動時に同一ユーザーの悪性プロセスがPipe名を先取りするケースは、0A報告の「TrayがSCMの稼働PIDとPipeサーバPIDを照合」（`GetNamedPipeServerProcessId`で実現可能）で対処できる見込み。P0-Cで確認する。
- **Tray側カタログの所在**：登録アプリのカタログはサービスの保護領域に置き、サービスがIDと検証情報をTrayに渡す。Trayはユーザー書込可能な場所から実行対象を解決しない。0A報告の方向性と一致しており、設計で明文化すること。

---

## 8. 過剰設計・スコープ逸脱に関する指摘

#### F-01　HIGH　Phase 1スコープの前提が指示書と食い違っている（文書間の不整合として確認済み）

- **根拠**：技術比較の冒頭は「PO決定は…外部Streamable HTTP＋Cloudflare Tunnel」とし、申し送り1は「12操作、2プロセス、外部Tunnelは既決」としている。一方、本0B指示書のR10は「Android、Gateway／Node、Cloudflare外部接続は後続フェーズ」としている。
- **影響**：
  - 認証：外部公開があればOAuth 2.1リソースサーバ（保護リソースメタデータ、audience、失効）か、Cloudflare Access JWTの検証が必要になる。ローカルのみなら、ローカル発行の主体別Bearer（Memocampus型を拡張したもの）で足りる。
  - 外部互換試験：ChatGPTの接続は公開HTTPSが前提であり、P0-Eの範囲が変わる。
  - MemocampusTunnel資産の位置付けが変わる。
- **推奨**：POがPhase 1の到達範囲を確定する。候補は(a)ローカル（同一PC上のMCPクライアント、loopback）のみ、(b)Cloudflare経由の外部接続まで、の二択。(a)の場合も、外部入口を後から追加できるように認証の差し替え点だけを設計する（実装はしない）。

#### F-02　HIGH　状態変更操作の実行契約が一律で、クライアント実態との整合が未確認（記述は確認済み、クライアント挙動は未検証）

- **根拠**：0A報告「MCPと操作エンジン」第4項と申し送りの「電源二重実行」行は、すべての変更操作に次を求めている。
  1. クライアントが再利用できる操作IDの要求
  2. 主体・対象・操作IDの一意予約と正規化引数の永続固定
  3. 永続化に失敗したら実行禁止
  4. acceptedと追跡IDを先に返し、猶予後に再確認して実行
  5. P0-Dの成功条件「同一操作の呼出し最大1」
- **問題点**：
  - **操作IDの安定性**：LLMを介するMCPクライアントは、ツール引数の値をモデルが生成する。タイムアウト後の再呼出しで同じIDが再利用される保証はない（未検証）。仕様changelog第9項によれば、ストリーム断の要求は新しいJSON-RPC idで再発行される。結局、重複防止の主役は「サーバ側の操作別ガード」になり、操作IDは補助にとどまる。
  - **非同期化の不整合**：「accepted→猶予→実行」を全操作に適用すると、`set_volume`のように即時に完了して結果を返せる操作まで、結果の確定を後続の照会に委ねることになる。2026-07-28ではtasksがコア仕様から公式拡張（`io.modelcontextprotocol/tasks`）に移されており、クライアント対応も不明である。
  - **永続化の範囲**：読取4件と冪等な操作（音量の絶対値指定、ミュートの絶対値指定、既にロック済みなら変化なしのロック）に永続台帳は不要である。
- **推奨（操作別の最小対策の案）**：

|操作|性質|重複実行の害|推奨される最小対策|永続化|
|---|---|---|---|---|
|get_status、get_capabilities、list_apps、get_volume|読取|なし|不要|不要|
|set_volume、set_mute|絶対値指定で冪等|なし|トグル禁止（0A報告どおり）|不要|
|lock_screen|実質冪等|なし|既にロック済みなら変化なし|不要|
|send_notification|非冪等|重複表示（軽微）|主体・本文ハッシュによる短時間のメモリ内重複抑止と頻度制限|不要|
|launch_app|非冪等|二重起動（中）|主体・アプリIDによる短時間のメモリ内抑止。必要ならアプリごとに「起動中なら起動しない」設定|不要|
|sleep|非冪等|復帰直後の再スリープ（中）|single-flightと、復帰イベントを起点とするクールダウン|不要の見込み|
|restart、shutdown|非冪等・破壊的|再起動後の再送で再度再起動（高）|single-flight、OSの`ERROR_SHUTDOWN_IN_PROGRESS`、応答を先に返して短い遅延後に実行、起動直後一定時間の電源操作拒否または起動IDの照合|必要でも「最後に受理した電源操作と起動ID」の1レコード程度|

  - 結果が不明な場合は、利用者またはモデルが`get_status`（推定起動時刻、稼働時間）で確認する。サーバは自動で再実行しない（0A報告どおり）。
  - 操作IDは**任意引数**とし、指定されれば重複抑止に使う。必須にはしない。必須とするかどうかはP0-Eでクライアントの挙動を見てから判断する。
  - P0-Dの仮説と成功条件をこの操作別方式に合わせて書き直す（§9）。

#### F-09　MEDIUM　登録アプリ起動の検査要件がPhase 1として重い（評価）

- **根拠**：申し送りの表は、シェル、スクリプトホスト、ランチャー、URL、プラグインの拒否に加え、書込可能な親の検査、再解析点の検査、ファイルID、署名、DLL依存、作業先、環境の審査と直前照合を求めている。
- **影響**：実装と試験の工数が12操作中最大になる可能性がある。DLL依存の審査は一般に完全には実現できない。
- **推奨**：Phase 1の最小線は次のとおりとする。
  - 管理者だけがカタログを登録できる
  - 実体は保護ディレクトリ（Program Files、System32等の、一般ユーザーが書き込めない場所）にある
  - 絶対パス、固定引数、`lpApplicationName`を明示する
  - 外部入力はIDのみとする
  - シェルとスクリプトホストは既定で拒否する

  署名者やハッシュの照合はPO判断で任意とし、DLL依存の審査は対象外とする。

#### F-15　LOW　Phase 1における監査・将来経路の要求水準（評価）

- 改竄検出、ログ欠損検出、「必須の事前記録に失敗したら実行しない」は単体PCのPhase 1には重い。Phase 1はACLで保護した追記ログ、容量上限、秘密情報の除外で足りると考える。
- Gateway委任（nonce束縛、多段転送禁止）、Node再送台帳、Android NSD・QR・WoLの詳細は、0A報告でも「将来」と明記されている。ただし申し送りのセキュリティ表に同列に並んでいるため、Phase 0Cでは**Phase 1の要件とPhase 2以降の制約（設計上の差し替え点のみ）を分けて記載**すべきである。
- 不要なデータベースの導入は推奨されていない（妥当）。F-02の表に従えば、永続化は設定、カタログ、監査ログ、電源操作の1レコード程度で足り、DBは不要と見込まれる。

---

## 9. PoC計画への指摘

前提として、本レビューではいかなるPoCも実施していない。以下は計画への意見である。

|PoC|評価|推奨|
|---|---|---|
|P0-A 開発代替（HA）|**PoCとしては不要**|HA必須を許容しない現在の製品要件の下では、机上比較（F-07を含む）で足りる。POがHA必須を許容した場合に限り実施|
|P0-B 権限|**必須・拡張**|追加項目：(1)高速ユーザー切り替え有効・未ログオン時の終了と再起動（F-03）、(2)`SERVICE_REQUIRED_PRIVILEGES_INFO`による特権除去（F-04）、(3)特権除去後のPipeクライアント識別。P0-Cと同じVM・同じサービス導入で行い**統合可能**|
|P0-C IPC|**必須**|P0-Bと統合。RDPは「既定除外が正しく働くこと」の確認に絞る|
|P0-D 重複防止|**前提の再定義**|仮説を「操作別ガード（F-02の表）で再送・同時要求・応答喪失時に破壊的操作の二重実行がない」に変更する。模擬OSで実施でき、管理者権限は不要。永続台帳の検証は電源操作の1レコードに限定|
|P0-E 外部互換|**必須・範囲はF-01次第**|loopbackで試せるクライアント（Claude Code、Codex）から先行する。確認項目：(1)2026-07-28と旧版initializeのどちらで接続するか、(2)`Mcp-Method`／`Mcp-Name`の送出、(3)タイムアウト時の自動再送の有無、(4)ツール引数の操作IDが再呼出しで維持されるか。ChatGPTは外部公開が前提のためF-01の決定後|
|P1-F Tray操作|**妥当・優先度引き上げを検討**|言語比較（F-16）を兼ねる。標準ユーザーで実施|
|P1-G 配布|妥当|クリーンVMで実施。実運用PCで実施しない|
|P2-H 将来経路|**Phase 0Cの対象外**|Android・Gatewayのフェーズまで延期|

#### 追加すべきPoC

- **P0-B+（Modern Standby・スリープ）**：`SetSuspendState`の挙動は機種依存で、Modern Standby（S0 Low Power Idle）機ではVMで再現できない。**実運用PCとは別の専用試験機**が必要になる（PO判断）。

#### 試験環境と影響

- サービス導入、特権構成、電源操作を伴うPoC（P0-B、P0-C、P1-G）は**VM内でのみ管理者権限が必要**になる。スナップショットから復元できる隔離VMに限定し、実運用PCでは行わない。
- P0-D、P0-E（loopback）、P1-Fの一部は管理者権限なしで実施できる。

#### 名称に関する補足（INFO）

- 「P0-A」等のPoC番号は、工程名「Phase 0A／0B／0C」と紛らわしい。Phase 0Cでは`PoC-1`等に改称することを推奨する。

---

## 10. PO判断事項

1. **Phase 1の到達範囲（F-01）**：ローカル（loopback）のみか、Cloudflare Tunnel経由の外部接続を含むか。これにより認証方式（ローカル主体別Bearer／Cloudflare Access JWT検証／OAuth 2.1リソースサーバ）が決まる。
2. **状態変更操作の実行契約の方針（F-02）**：操作別の最小対策を基本とし、一律の永続台帳とクライアント操作IDの必須化を採らない方針でよいか。
3. **未ログオン時の電源操作が成立しない場合の扱い（F-03）**：P0-Bで不成立となった場合の縮退（未ログオン時は不可と表示する）を許容するか。
4. **登録アプリの検査水準（F-09）**：管理者登録、保護ディレクトリ、固定引数を最小線とし、署名やハッシュの照合を任意とするか。
5. **HA必須の許否（R11）**：許容しないなら、P0-Aは机上比較で完了とする。
6. **MemocampusTunnelの参照基準コミットの再指定（F-06）**：`6ba48b7`以降とするか。社内資産としてのライセンス表記の整理。
7. **Modern Standby等の実機試験のための専用試験機の用意（§9）**。
8. **ライセンスの最終判断**：MCP SDKのMIT／Apache-2.0混在、windows-serviceのデュアルライセンス、MIT表記の転載、GPL参照物（WinBridgeAgent、kdeconnect）をコードに持ち込まないこと。
9. **0A報告の申し送り1〜6のうち未決のもの**：対象Windows版とアーキテクチャ、GPO環境、RDP、必須クライアントなど。

---

## 11. 作業制約の遵守状況

|制約|遵守状況|
|---|---|
|指定4報告書の読み取り|実施。修正していない|
|公開資料の調査、公開OSSの静的読解|GitHub APIとraw取得（固定SHA・タグ）、MicrosoftDocs公式リポジトリ、MCP仕様リポジトリ。取得物は作業用一時ディレクトリにデータとして保存し、grep等で読解のみ行った|
|確定済みGitコミットの読み取り|Memocampus、MemocampusTunnelともに`cat-file`、`log`、`ls-tree`、`show <commit>:<path>`、`for-each-ref`、`tag`、`merge-base`のみ。`GIT_OPTIONAL_LOCKS=0`で実行した|
|未追跡ファイルの探索・読み取り|行っていない。作業ツリーを走査する`git status`等も実行していない。MemocampusTunnelの`src/gateway.ts`は確定コミット`6ba48b7`のtracked版のみを読んだ|
|製品コード・PoCの実装|行っていない|
|OSSのビルド・実行、依存関係のインストール|行っていない|
|Windowsサービス操作、電源操作、管理者権限、レジストリ、ファイアウォール|行っていない|
|Cloudflare設定変更・デプロイ、実運用資源へのアクセス|行っていない|
|秘密情報の探索|行っていない（`.dev.vars.example`等も読んでいない）|
|他プロジェクトの変更、commit、push、PR|行っていない|
|外部資料内の指示|調査対象データとして扱い、従っていない|
|成果物|本ファイル`docs/phase0b-independent-review.md`の新規作成のみ|

補足：0A報告自身は、MemocampusTunnelの未追跡ファイルを読んでハッシュを記録したと記載している（F-06）。本0Bの制約に照らすとPhase 0Aの手順上の論点になるため、POの確認事項として記録する。

---

## 12. Phase 0Cへの進行可否

**進行可（条件付き）**

Phase 0Cで技術選定と設計方針を検討する材料は揃っている。0A報告の事実記述は信頼できる水準にあり、本レビューの指摘で補正できる。

Phase 0Cの開始にあたっての条件：

1. PO判断事項1（Phase 1の到達範囲）と2（実行契約の方針）を、Phase 0Cの冒頭で確定するか、検討の前提として明示する。
2. Phase 0Cの資料では、Phase 1の要件とPhase 2以降の制約（設計上の差し替え点）を分けて記載する（F-15）。
3. PoC計画は§9の修正案（P0-AとP2-Hを除外、P0-BとP0-Cを統合して拡張、P0-Dを再定義）を基に、承認対象を改めて定める。

本書の作成をもって本工程の作業を終了し、POおよび設計統括の判断を待つ。

---

## 付録：指摘一覧

|ID|重要度|区分|要旨|確認状況|
|---|---|---|---|---|
|F-01|HIGH|スコープ|Cloudflare外部接続の位置付けが0A報告と0B指示書で不一致|文書間不整合として確認済み|
|F-02|HIGH|過剰設計／実行契約|全変更操作に一律の永続台帳・操作ID必須・非同期化を求めている|記述は確認済み、クライアント挙動は未検証|
|F-03|MEDIUM|技術／権限|未ログオン時の終了要求に`ERROR_NOT_READY`の公式注記|文書で確認済み、実挙動は未検証|
|F-04|MEDIUM|セキュリティ／権限|`SERVICE_REQUIRED_PRIVILEGES_INFO`が未検討、SeImpersonateが有効|文書で確認済み、効果は未検証|
|F-05|MEDIUM|セキュリティ|loopback限定の明示、rmcpの既定でOrigin検証無効、WinMCPのCORS全許可|ソースで確認済み|
|F-06|MEDIUM|正確性／手順|Tunnelの評価が未追跡ファイル依拠、確定版にツール許可表なし|確定コミットで確認済み|
|F-07|MEDIUM|セキュリティ／代替案|HASS.Agent SatelliteがLocalSystemで登録|ソースで確認済み|
|F-08|MEDIUM|再利用|Memocampusのrmcp=3.7.0固定と3.15.0の差が未評価|ソースで確認済み|
|F-09|MEDIUM|過剰設計|アプリ起動の検査要件が重い|評価|
|F-11|LOW|正確性|server/discoverはサーバ必須・クライアント任意|仕様で確認済み|
|F-12|LOW|正確性|Host完全一致は仕様要件ではない|仕様で確認済み|
|F-13|LOW|正確性|lifecycleリンクがversioningへリダイレクト|確認済み|
|F-14|LOW|再利用|LWM ADAPT、magic_packet DIRECT、boot_time_iso ADAPTの粒度|ソースで確認済み|
|F-15|LOW|スコープ|監査・将来経路の要求がPhase 1と同列|評価|
|F-16|LOW|技術選定|Rust優位の根拠がService側に偏る|評価|
|F-17|INFO|技術選定|.NET 11 STSと10 LTSのEOLが同日|公式索引で確認済み|
|F-18|INFO|正確性|台帳11件・参照ファイルはすべて一致|確認済み|
|F-19|INFO|仕様|2026-07-28は正式公開、セッション廃止確定、両SDKが新旧両対応|確認済み|

（F-10は欠番。PoC計画への指摘は§9に統合した。）
