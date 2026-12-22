# Phase 1-1D Round 2　独立レビュー指摘対応報告書

- 作成日：2026-12-21 JST
- 対象ブランチ：`feat/phase1-1-ipc-foundation`（Base `HEAD`：`eedb83773559f918713508dbe1777f9de4c78be2`）
- 対象指摘：Claude Code Round 1 独立レビュー（`PASS WITH NOTES`：CRITICAL 0 / HIGH 0 / MEDIUM 2 / LOW 8）
- 状態：Round 2 限定修正・自動試験・Releaseビルド完了（`commit`・`push` なし、実機未実行）

> [!NOTE]
> `docs/phase1-1-ipc-independent-review.md` について：Claude CodeによるRound 1レビュー本文の原本が本ワークスペース内に存在しないため、内容を創作・推測して保存することは行っていない。POまたはレビュアーが原本を無改変で同パスへ配置する運用とする。

---

## 1. 指摘別の対応結果

|ID|重要度|判定|対応内容|
|---|---|---|---|
|**M-01**|MEDIUM|**RESOLVED**|`ServiceSidHelper.OwnerRightsSid`（`S-1-3-4`）を追加し、`PipeSecurityBuilder.Build` / `BuildClientOnlyForTesting` に `Allow S-1-3-4 ReadPermissions | Synchronize`（`0x00120000`）を追加して暗黙の所有者 `WRITE_DAC`（`ChangePermissions`）を抑止。専用Service SIDの `FullControl` とClientの `ClientAllowedRights`（`CreateNewInstance` 非付与）を維持し、`S-1-5-19` 共通権限は付与していない。`SetOwner` は強制しない。実SCM環境での実所有者SID確認はスモーク試験項目に残置。|
|**M-02**|MEDIUM|**RESOLVED**|`Program.cs` および `TrayApplicationContext` 初期化時に `WindowsFormsSynchronizationContext` を確実に確立してから非null `_uiContext` を捕捉し、背景スレッド直接UI更新の `else` 分岐を削除。終了中・破棄済み後の遅延コールバックを安全に無視するガードと例外捕捉を追加。さらに `IpcPipeClient.SetState` で `StateChanged` コールバック例外を捕捉して警告ログに留め、IPC通信ループへの伝播を防止。|
|**L-01**|LOW|**RESOLVED**|`IpcPipeServer.SendPingCoreAsync` を `PingAttemptResult`（`Succeeded` / `SkippedBusy` / `Failed`）化し、`InFlightLock.WaitAsync(0)` 未取得時は `SkippedBusy` を返してその回の定期Pingを省略。正当接続を `PING_FAILED` で切断しない。|
|**L-02**|LOW|**RESOLVED**|`IpcPipeServer` に `TrackedPipe` による保持ハンドル数 `_openPipeHandles` 管理、`_listeningPipe` 破棄による確実な `StopAsync` 終了、および `ServerFaulted` イベントを導入。`CreatePipeStreamFactory` を `Func<bool, NamedPipeServerStream>?` に変更し、保持ハンドル0件時の再作成では `firstInstance: true`（`FILE_FLAG_FIRST_PIPE_INSTANCE`）で排他再確保を実行。再確保で競合（`PipeNameConflictException` / `UnauthorizedAccessException`）した場合は未知Pipeへ参加せず `IPC_DISABLED_PIPE_CONFLICT` でIPCのみ安全に停止。|
|**L-06**|LOW|**RESOLVED**|`PipeIpcHostedService.StartAsync` で `new IpcPipeServer(...)`・イベント購読・`StartAsync` を単一 `try` ブロックへ収め、`ArgumentException` / `IOException` / `Win32Exception` / `UnauthorizedAccessException` / `InvalidOperationException`（新設 `IpcSecurityInvariantException` を除く）でIPCのみ縮退（`IPC_DISABLED_INIT_ERROR` / `IPC_DISABLED_START_ERROR`）しService稼働を継続。偽装復帰失敗は `IpcSecurityInvariantException` として握り潰さず伝播。|
|**L-03**|LOW|**RESOLVED**|`docs/phase1-1-ipc-implementation-report.md` に、接続確立時（`LogonLuid` 検証・記録）と接続後Ping前再検証（WTS状態のみ、トークン再照合は未実装）の境界を明記。|
|**L-07**|LOW|**RESOLVED**|`docs/phase1-1-ipc-implementation-report.md` に、実Pipe試験の `SameUserRealTokenVerifier` と本番 `WindowsClientConnectionVerifier`（偽装復帰検証・クロスアカウント動作を含む）の区別を明記。|
|L-04 / L-05 / L-08|LOW|**DEFERRED**|指示どおり今回未対応（後続フェーズ申し送り）。|

---

## 2. 追加・変更した自動試験

- `IpcSecurityTests`：`OWNER RIGHTS (S-1-3-4)` ACE存在・`ReadPermissions | Synchronize` のみ・`ChangePermissions`/`CreateNewInstance`/`WriteData`/`ReadData` 非付与・Service SID `FullControl`・`LocalService` 不在を検証。
- `IpcRealPipeTests`：
  - M-01実Pipe試験：`PipeAccessRights.ReadData | PipeAccessRights.ChangePermissions` がPipe所有者自身からも `UnauthorizedAccessException` で拒否され、`ClientAllowedRights` は接続成功し、`PipeDirection.InOut` は引き続き拒否されることを実証。
  - M-02試験（2件）：STAスレッド上の `SynchronizationContext.Current == null` 状態からの `TrayApplicationContext` 初期化・背景スレッド通知によるUI更新・Dispose後遅延通知の安全性、および `IpcPipeClient.StateChanged` が例外を投げてもハンドシェイクとPing/Pongが継続することを確認。
  - L-01実Pipe試験：遅延Pongで `InFlightLock` を保持したまま複数回の定期Ping周期（`80ms` × `250ms`）を経過させ、定期Ping省略時に接続が維持されることを確認。
  - L-02実Pipe試験：待機インスタンス生成失敗後に保持ハンドル0件となった状態で、(A) 排他再確保（`firstInstance: true`）で復旧、(B) 先取り競合時は `firstInstance: false` へフォールバックせず `ServerFaulted("IPC_DISABLED_PIPE_CONFLICT")` で停止することを確認。
- `ServiceTests`（T16）：不正 `PipeName` により `new IpcPipeServer(...)` が `ArgumentException` を投げた際にIPCのみ `IPC_DISABLED_INIT_ERROR` で縮退し、HTTP `/health` が `200 {"status":"ready"}` を維持することを確認。

## 3. ビルド・自動試験結果

- SDK：`10.0.405`
- `dotnet restore AgentConnector.slnx --locked-mode`：全5プロジェクト成功
- `dotnet build AgentConnector.slnx -c Release --no-restore`：**0 警告 / 0 エラー**
- `dotnet test AgentConnector.slnx -c Release --no-build --no-restore --blame-hang-timeout 30s`：**55 / 55 PASS**（`AgentConnector.Service.Tests`: 21/21、`AgentConnector.Ipc.Tests`: 34/34、失敗0・スキップ0）

---

## 4. 残存事項

- `docs/phase1-1-ipc-independent-review.md`：Claude Code Round 1原本の無改変配置待ち（PO/レビュアー対応）。
- 実SCM環境での `NT SERVICE\AgentConnector`（`SERVICE_SID_TYPE_UNRESTRICTED`）・実Pipe所有者SID・本番 `WindowsClientConnectionVerifier`・WTS実効権限・クロスアカウント拒否（最小実機スモーク試験項目）。
- 申し送り：L-04、L-05、L-08、`SERVICE_REQUIRED_PRIVILEGES_INFO`、マルチユーザー/RDP対応。
- Phase 1A継承例外 **EX-01〜EX-07** は状態維持（EX-01/EX-02はPhase 1G完了時までの正式リリース必須ゲート）。
