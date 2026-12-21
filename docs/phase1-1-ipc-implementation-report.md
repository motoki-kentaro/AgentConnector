# Phase 1-1C　IPC基盤・最小Tray 実装契約および試験報告書

- 作成日：2026-12-21 JST
- 対象リポジトリ：`motoki-kentaro/AgentConnector`
- 作業ブランチ：`feat/phase1-1-ipc-foundation`（基点：`main` = `eedb83773559f918713508dbe1777f9de4c78be2` / PR #1 Merge commit）
- SDK：.NET `10.0.405`（`net10.0-windows`、追加外部NuGet依存：0件）
- 総合判定：**PASS WITH NOTES（実装・Releaseビルド警告0・自動試験50/50 PASS／実機権限境界・Service SID成立は未検証）**

> [!NOTE]
> 本工程では新規コードの `commit`・`push`、実サービス登録、OS設定/ACL変更、実機スモーク試験は行っていない。独立レビュー完了後の承認を得てから次工程へ進む。

---

## 1. 実装構成とファイル

|プロジェクト|役割|外部NuGet直接依存|
|---|---|---|
|`src/AgentConnector.Ipc`|共有IPCプロトコル、フレーミング、Pipe生成/ACL、Service SID・設定検証、セッション検証、Pipe Server / Client|0件|
|`src/AgentConnector.Service`|既存Windows Serviceへ `PipeIpcHostedService` を統合（IPC障害時は機能縮退しHTTP `/health` を維持）|`Microsoft.Extensions.Hosting.WindowsServices 10.0.16`（既存のみ）|
|`src/AgentConnector.Tray`|最小WinForms Tray（`NotifyIcon` 状態表示、最小コンテキストメニュー、`終了`、単一インスタンスMutex、自動再接続）|0件|
|`tests/AgentConnector.Ipc.Tests`|プロトコル/フレーミング・セキュリティポリシー単体試験＋同一ユーザー実Named Pipe/Win32 API試験（30件）|既存xUnit系3件のみ|
|`tests/AgentConnector.Service.Tests`|既存HTTP `/health` 17試験維持＋IPC統合ライフサイクル3試験（20件）|既存xUnit系3件のみ|

---

## 2. 最小IPCプロトコル契約（Protocol v1）

- **トランスポート**：`\\.\pipe\AgentConnector.Phase1.Ipc.v1`（バイトモード、`PIPE_REJECT_REMOTE_CLIENTS = 0x00000008`、`FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000`）
- **フレーミング**：4バイト符号なしリトルエンディアン長（`uint32`）＋厳格UTF-8 JSON本体（`throwOnInvalidBytes: true`）
- **最大メッセージサイズ**：`65,536` バイト（64 KiB）。長さ `0` または `> 65,536` は本文を読まず `INVALID_FRAME` で切断
- **JSON厳格パース**：`AllowDuplicateProperties = false`、`UnmappedMemberHandling = Disallow`、`AllowTrailingCommas = false`、`CommentHandling = Disallow`、`MaxDepth = 8`、`PropertyNameCaseInsensitive = false`
- **許可メッセージ種別（5種のみ）**：
  - `hello`（Tray → Service）：`protocolVersion`, `type`, `id`, `clientInstanceId`
  - `hello_ack`（Service → Tray）：`protocolVersion`, `type`, `id`, `replyTo`, `connectionId`, `serverInstanceId`
  - `ping`（**Service → Tray 専任**）：`protocolVersion`, `type`, `id`, `sentUtc`
  - `pong`（Tray → Service）：`protocolVersion`, `type`, `id`, `replyTo`, `receivedUtc`
  - `error`（構造化エラー通知）：`protocolVersion`, `type`, `id`, `code`, `replyTo`（任意）
- **要求ID・相関・同時実行**：全 `id` / `replyTo` は非空UUID形式（`"D"`）。接続ごとの同時処理中要求は `SemaphoreSlim(1, 1)` により **最大1件**。
- **タイムアウト・再接続**：接続 `3s` / ハンドシェイク `5s` / Ping `3s` / Ping間隔 `15s` / エラー送信猶予 `1s` / 再接続バックオフ `1s → 最大30s`。
- **ログ方針**：既存 `ILogger`（イベントコード・ConnectionId・PID・SessionId・固定エラーコードのみ）。**生ペイロード・秘密情報はログに出力しない**。
- **エラー応答・切断規則**：

|事象|応答エラーコード|切断|
|---|---|---|
|長さ0・64 KiB超過・途中切断|`INVALID_FRAME`|即時切断（既存正当接続には不干渉）|
|不正UTF-8・壊れたJSON・重複プロパティ・未知フィールド|`INVALID_JSON`|即時切断|
|`protocolVersion != 1`|`UNSUPPORTED_VERSION`|即時切断|
|5種以外の `type`|`UNKNOWN_MESSAGE_TYPE`|即時切断|
|不正UUID・空GUID|`INVALID_REQUEST_ID`|即時切断|
|ハンドシェイク先頭が `hello` 以外、タイムアウト、クライアント発の `ping` / 未対応 `pong`|`PROTOCOL_VIOLATION`|即時切断|
|クライアントSID不一致・昇格トークン・NETWORK・Service検証失敗|`AUTH_FAILED`|即時切断（Tray側は `hello` 送信前に0バイト切断）|
|Session 0・RDP・WTS取得不能・非アクティブ・複数アクティブ曖昧|`SESSION_INVALID`|即時切断（送信前再検証で旧世代失効）|

※エラー通知はベストエフォート（1秒タイムアウト）で送信した直後にPipeハンドルを破棄する。

---

## 3. 権限境界・Service SID・機能縮退

### 3.1 Pipe DACLとClient要求アクセスマスクの整合

- 継承保護（`SetAccessRuleProtection(true, false)`）を適用し、以下の明示ACEのみ設定：
  1. `Deny` `NT AUTHORITY\NETWORK`（`S-1-5-2`）`FullControl`
  2. `Deny` `ANONYMOUS LOGON`（`S-1-5-7`）`FullControl`
  3. `Allow` `OWNER RIGHTS`（`S-1-3-4`）`ReadPermissions | Synchronize` のみ（**オブジェクト所有者に暗黙付与される `WRITE_DAC` / `ChangePermissions` を抑止**。.NET `PipeAccessRule` の `Allow` 規則仕様により `Synchronize` が付与される）
  4. `Allow` `NT SERVICE\AgentConnector`（Service SID）`FullControl`
  5. `Allow` `<targetUserSid>` `ReadData | WriteData | ReadAttributes | Synchronize`（`0x00100083`）
- ※`PipeSecurity.SetOwner` による所有者SID強制設定は、Service SIDに対する所有者特権がない環境では失敗するため行わない。実SCM起動時の実際の所有者SID確認は最小実機スモーク試験項目として維持する。
- **重要な整合確認**：`NamedPipeClientStream(..., PipeDirection.InOut, ...)` は `GENERIC_WRITE`（`FILE_CREATE_PIPE_INSTANCE = 0x4` を含む）を要求するため、Clientに `CreateNewInstance` を付与しないDACL下では `UnauthorizedAccessException` で拒否される。Client実装では `PipeAccessRights` オーバーロードで上記 `0x00100083` を明示指定し、カーネル実Pipe試験で両方向（`PipeDirection.InOut` 拒否 / `ClientAllowedRights` 成功）を確認した。
- `PipeSecurityBuilder` は汎用共有アカウント（`S-1-5-19` `LocalService`、`S-1-5-20` `NetworkService`）や広範グループをサーバー主体・対象ユーザーとして拒否する。

### 3.2 Service SID（`SERVICE_SID_TYPE_UNRESTRICTED`）対応

- 算出・`sc.exe showsid AgentConnector` 照合済み Service SID：
  `S-1-5-80-606123155-3392628143-1434798452-1896276675-2219041973`
- `LocalService` 実行アカウントは維持。`target-user.json` 保護検証（`WindowsConfigProtectionValidator`）およびPipe DACLで専用Service SIDのみを使用し、共通 `S-1-5-19` 許可は付与しない。
- SCM登録での `SERVICE_SID_TYPE_UNRESTRICTED` 有効化および実機でのトークン保持確認は**未実施**（後続の承認済みスモーク試験で確認予定）。実機成立前に採用成功とは判定しない。
- `SERVICE_REQUIRED_PRIVILEGES_INFO` による特権最小化は指示どおり後続フェーズへ延期。

### 3.3 双方向検証・偽装制御・接続世代

- **Tray → Service（送信前ゲート）**：`OpenSCManagerW` / `OpenServiceW` / `QueryServiceStatusEx` / `QueryServiceConfigW` で `SERVICE_RUNNING`・非ゼロPID・`StartName == NT AUTHORITY\LocalService` を確認し、`GetNamedPipeServerSessionId == 0` かつ `GetNamedPipeServerProcessId == SCM PID` を前後照合。不一致時は **1バイトも送らず即切断**。
- **Service → Tray（初回 `hello` 読取後）**：`GetNamedPipeClientProcessId` / `GetNamedPipeClientSessionId` 取得後、**同期専用**の `pipe.RunAsClient(...)`（内部で `await`・I/O・ログ一切なし）で `TokenUser`・`TokenSessionId`・`TokenStatistics.AuthenticationId`（Logon LUID）・`TokenElevation`・`NETWORK` グループ・`ImpersonationLevel == Identification` を取得し、`finally` でスレッドのインパーソネーションレベル復帰を検証（未復帰時は例外停止）。
- **WTSセッション検証**：`WTSEnumerateSessionsW` / `WTSQuerySessionInformationW` / `WTSGetActiveConsoleSessionId` で、対象ユーザーSIDのアクティブセッションが**厳密に1件**かつ `Active` / `Console`（RDP拒否）であることを確認。
- **接続世代管理と再検証範囲（L-03明確化）**：認証通過後にのみ `_activeConnection` へ昇格。未認証・拒否接続は既存の正当な接続を絶対に追い出さない。
  - **接続確立時（`hello` 受信後）**：`TokenUser`・`TokenSessionId`・`TokenStatistics.AuthenticationId`（Logon LUID 非ゼロ確認）・`TokenElevation`・`NETWORK` グループ・`ImpersonationLevel == Identification` およびWTS一意性を検証し、`ConnectionGeneration` に記録する。
  - **接続後の再検証（`Ping` 送信直前）**：`IWtsSessionReader` によるアクティブConsoleセッション・対象SID一意性の再確認のみを行う。**接続後にクライアントトークンの `LogonLuid` を再取得・再照合する処理は未実装**である（再ログイン・切断はEOFおよび新接続による世代差し替え、またはWTSセッション状態変化で失効）。

### 3.4 機能縮退（IPCフェイルクローズ／Service稼働継続）

`PipeIpcHostedService.StartAsync` は以下の場合、**IPCのみ無効化（`ServiceIpcStatus.Disabled`）**し、Service本体およびHTTP `/health`（`200 {"status":"ready"}`）の稼働を維持する。

- オプション無効化（`IPC_DISABLED_BY_OPTION`）
- Service起動時に専用Service SID不在（`IPC_DISABLED_SERVICE_SID_ABSENT`）
- `target-user.json` 不在・不正・サイズ超過・再解析点・ACL不備・`allowRdp: true`・不正SID
- Pipe名競合・先取り検出（`IPC_DISABLED_PIPE_CONFLICT`）
- その他IPC起動例外（`IPC_DISABLED_START_ERROR`）

---

## 4. 自動試験結果（モック／単体 vs 実Windows API）

実行条件：`dotnet restore AgentConnector.slnx --locked-mode` → `dotnet build AgentConnector.slnx -c Release --no-restore`（**警告0・エラー0**）→ `dotnet test AgentConnector.slnx -c Release --no-build --no-restore`

|スイート|結果|区分|
|---|---|---|
|`AgentConnector.Service.Tests`|**20 / 20 PASS**（既存17件無改変＋T13〜T15新規3件）|実Kestrel / 実Named Pipe（一部モック検証器）|
|`AgentConnector.Ipc.Tests`|**30 / 30 PASS**（0 fail, 0 skip）|下記内訳参照|

### 4.1 区分別内訳

- **モック／純粋単体試験（実機権限境界の証明ではない）**：
  - `IpcProtocolAndFramingTests`：正常往復、1バイト分割フレーム、長さ0/超過、途中切断、不正UTF-8、不正JSON、重複プロパティ（`hello` / `error`）、未知フィールド、未知 `type`（`exec`）、バージョン不一致（`2`）、不正/空UUID
  - `IpcSecurityTests`：Service SID算出式照合、`PipeSecurityBuilder` 明示DACL内容・汎用SID拒否、`TargetUserConfigLoader` 不正設定各種・不在フェイルクローズ、`WindowsConfigProtectionValidator.ValidateAcl` 読取専用Service SID許可／書込可・`S-1-5-19` 拒否、`ClientAccessPolicy`（別SID・昇格・NETWORK・Impersonation・Session 0・Session不一致・WTS取得不能・RDP・複数アクティブ曖昧・高速ユーザー切替）
- **実Windows API／実Named Pipe試験（同一非昇格ユーザー実行）**：
  - `RealPipe_ClientAllowedRightsConnectsAndPipeDirectionInOutIsDenied`：実 `CreateNamedPipeW` + `PIPE_REJECT_REMOTE_CLIENTS` + `FILE_FLAG_FIRST_PIPE_INSTANCE` 上で `PipeDirection.InOut` がカーネルから `UnauthorizedAccessException` で拒否され、`ClientAllowedRights` のみ接続・通信可能であることを実証
  - `RealPipe_FirstPipeInstanceDetectsSquatting`：先取りPipeに対する `PipeNameConflictException`
  - `RealPipe_HandshakeAndServiceInitiatedPingPong_WithRealTokenVerification`：実Pipe + `GetNamedPipeClientProcessId`/`SessionId` + 同期 `RunAsClient(Identification)` + `GetTokenInformation` によるハンドシェイクとService発Ping/Pong（※**L-07明確化**：この試験はテスト用ヘルパー `SameUserRealTokenVerifier` が同一のWin32 API群を呼ぶものであり、本番クラス `WindowsClientConnectionVerifier` 全体〔`finally` での偽装復帰検証を含む〕を直接呼び出した試験ではない。本番クラス全体およびクロスアカウント挙動は実機スモーク試験対象）
  - `RealPipe_FakeServiceRejectedBeforeSendingAnyBytes`：偽Service判定時に **0バイト送信（即EOF）** で切断
  - `RealPipe_UnauthenticatedClientDoesNotEvictLegitimateClient`：未認証クライアント拒否後も正当クライアントがPing/Pong継続
  - `RealPipe_StaleGenerationInvalidatedOnSessionSwitchAndReplacedByNewValidGeneration`：正当新世代への差し替えと、セッション切替時の旧世代即時失効
  - `RealPipe_DisconnectReconnectAndServiceRestartReconnect`：Service停止・再起動後の自動再接続
  - `RealPipe_HandshakeTimeoutAndPingTimeout`：ハンドシェイクおよびPingタイムアウト切断
  - `TraySingleInstanceGuard_PreventsDuplicateInSameSession`：実 `Local\` セッションMutexによる重複起動防止
  - `ServiceTests` T13〜T15：設定未登録・Pipe競合時の機能縮退（HTTP `/health` 200維持）とIPC稼働＋HTTP `/health` 共存

> [!IMPORTANT]
> 上記の実Pipe試験は**同一非昇格テストユーザー**での実行であり、`LocalService`（Session 0）＋`SERVICE_SID_TYPE_UNRESTRICTED` 環境での**クロスアカウント権限境界の実機証明ではない**。

---

## 5. 未検証事項・残存リスク

1. **実機クロスアカウントIPC疎通（未検証）**：`LocalService`（`SERVICE_SID_TYPE_UNRESTRICTED`）作成Pipeへの非昇格標準ユーザー接続、`target-user.json` のService SID単独読取。
2. **`LocalService` からの `WTSEnumerateSessionsW` / `WTSQuerySessionInformationW`（未検証）**：実機権限エラーになる場合はフェイルクローズで `SESSION_INVALID` となる（`LocalSystem` 切替や権限緩和は行わず報告）。
3. **別アカウントからのカーネルACL拒否（未検証）**：未登録ユーザーによる接続拒否およびログアウト/再ログイン時の新 `AuthenticationId` 遷移。
4. **Tray → Service のSCM検証実機動作（未検証）**：非昇格標準ユーザーから `WindowsServiceAuthenticityVerifier` による実 `AgentConnector` サービス照合。
5. **同一ユーザー・同一セッション内の別プロセス識別（設計上の保証範囲外）**：SID・SessionId・Logon LUIDだけでは完全排除できないため、Tray→Serviceに汎用RPC・操作権限を持たせない境界を維持する。
6. **Phase 1A継承例外 EX-01〜EX-07**：状態維持（EX-01/EX-02はPhase 1G完了時までの正式リリース必須ゲート、EX-06/EX-07残置資産は未変更）。

---

## 6. 最小実機スモーク試験案（独立レビュー・PO承認後に実施）

1. 隔離手順で `AgentConnector.Service`（`LocalService` + `sc.exe sidtype AgentConnector unrestricted`）と保護済み `%ProgramData%\AgentConnector\target-user.json`（Admin/SYSTEM FullControl、`NT SERVICE\AgentConnector` Readのみ、POユーザーSIDのみ）を配置・起動する。
2. 実SCM環境でのPipeオブジェクトの実際の所有者SID・`OWNER RIGHTS (S-1-3-4)` を含むDACL、および本番 `WindowsClientConnectionVerifier` の偽装復帰動作を確認する。
3. Tray未起動時にHTTP `GET /health` が `200 {"status":"ready"}` であること、およびサービスログに `IPC_SERVER_STARTED` が記録されることを確認する。
4. 非昇格のPOユーザーで `AgentConnector.Tray.exe` を起動し、通知領域表示が「サービス接続済み」になり、Service/Tray双方で接続・Ping/Pong成功が記録されることを確認する。
5. Trayの重複起動が即終了すること、Tray終了・再起動で再接続すること、Service再起動で新PID照合の上自動再接続することを確認する。
6. （既設の別アカウントがある場合のみ）未登録ユーザーからの接続拒否とログオフ/再ログイン時の世代更新を確認する。
7. 異常（WTS拒否・Service SID欠落等）が発生した場合は `LocalSystem` 切替やACL緩和を行わず即中止・報告し、試験終了後に一時配置物を撤去する。
