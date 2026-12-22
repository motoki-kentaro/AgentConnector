# Phase 1-1D Round 2 最終限定差分レビュー

- 実施日：2026-12-21 JST
- 対象：`feat/phase1-1-ipc-foundation`（Base HEAD `eedb83773559f918713508dbe1777f9de4c78be2`、Round 1・Round 2 とも未コミット）
- 照合元：`docs/phase1-1-ipc-independent-review.md`（Round 1 原本）、`docs/phase1-1-ipc-round2-implementation-report.md`
- 範囲：Round 1 指摘 M-01 / M-02 / L-01 / L-02 / L-06 / L-03 / L-07 の修正箇所と、その修正によって新たに生じる問題に限定した（全面レビューは繰り返していない）

---

## 0. Round 1 レビュー原本の保存

- `docs/phase1-1-ipc-independent-review.md` として保存した。
- 保存元は、Round 1 の回答を `/copy` で書き出したファイル `<TEMP>\claude\response.md`（2026-12-21 21:01:33 作成、15,088 bytes）。
- バイト単位で複写し、内容は一切変えていない。SHA-256 は保存元・保存先とも `7B5B4A8196D06AC6C80454C0766D115F7B220B6615004E1E89DC49B78682D9A0` で一致する（公開リポジトリへの収録にあたり、ローカルの `%TEMP%` パスのみ匿名化する前の原本の SHA-256）。
- 末尾の「まだ保存していません」という一文も、原本の文面としてそのまま残している。

---

## 1. 総合判定：**PASS WITH NOTES（レビュー完了）**

- Round 1 で実機スモーク前の必須修正とした M-01 と M-02 は、どちらも解消した。
- L-01、L-02、L-06 も、指摘した欠陥そのものは解消した。
- 重大な新規不具合はない。LOW を3件記録する（N-01〜N-03）。いずれもスモーク移行を妨げるものではない。

---

## 2. 解消判定

### M-01 OWNER RIGHTS：**解消**

| 確認項目 | 結果 | 根拠 |
|---|---|---|
| OWNER RIGHTS の ACE | `S-1-3-4` に `ReadPermissions \| Synchronize` の Allow ACE がある。所有者の暗黙権限は READ_CONTROL と SYNCHRONIZE だけに制限される | `PipeSecurityBuilder.cs:59`、`IpcPipeRights.OwnerRightsAllowed`（同:29）、`ServiceSidHelper.cs:38` |
| 暗黙の WRITE_DAC の抑止 | 抑止される。実 Pipe 試験では、所有者自身が `ReadData \| ChangePermissions` で接続しようとしても `UnauthorizedAccessException` になる。Round 1 の実証（`t4-pipe-owner.ps1`）で成功していた操作と同じものが拒否に変わった | `IpcRealPipeTests.cs:47-57` |
| Service SID の権限 | 明示的な FullControl を維持している（`PipeSecurityBuilder.cs:62`）。OWNER RIGHTS の ACE は所有者の**暗黙**権限だけを制限するので、明示 ACE の効果は変わらない | 同上 |
| 正当な Client | `ClientAllowedRights`（0x100083）での接続とデータ転送が成功する | `IpcRealPipeTests.cs:59-68` |
| CreateNewInstance | Client にも OWNER RIGHTS にも付与されていない。`PipeDirection.InOut` は引き続き拒否される | `IpcRealPipeTests.cs:41-45`、`IpcSecurityTests` |
| 試験の妥当性 | 妥当。試験用の DACL（`BuildClientOnlyForTesting`）は、本番と同じ OWNER RIGHTS の ACE を含む | `PipeSecurityBuilder.cs:88` |

補足（新しい不具合ではない）：
- 実所有者が共有の `S-1-5-19` になった場合、他の LocalService プロセスは READ_CONTROL を使ってパイプインスタンスに接続し、ハンドシェイクのタイムアウト（5秒）まで占有できる。
- これは修正前から暗黙権限として存在した。修正後は WRITE_DAC が取れないため、DACL の改ざんはできない。影響は、未認証の占有と同じ一時的な DoS にとどまる。
- 実所有者の SID は、指定どおりスモーク試験で確認する。

### M-02 Tray UI マーシャリング：**解消**

| 確認項目 | 結果 | 根拠 |
|---|---|---|
| 同期コンテキストの確立後に取得しているか | している。`Program.Main` と、コンストラクタの冒頭（Control 生成前）の両方で、`WindowsFormsSynchronizationContext` が未設定なら設定してから取得する。`_uiContext` は readonly で、null にならない | `Tray/Program.cs:15-16`、`TrayApplicationContext.cs:16-20` |
| UI を直接更新する経路 | 削除された。`OnClientStateChanged` は `Post` だけを行う | `TrayApplicationContext.cs:51-65` |
| Dispose 後の遅延コールバック | 安全。`_exiting` で早期に戻る。`Post` が失敗した場合（ODE を含む InvalidOperationException）は捕捉する。`UpdateUi` 側でも `_exiting` と `IsDisposed` を再確認する | 同:53-80、`Dispose`（同:100-115）は `_exiting=1` を設定してから破棄する |
| UI 側の例外が IPC へ伝わらないか | 伝わらない。UI の更新は UI スレッドへ Post されるので、通信スレッドには戻らない。加えて、`IpcPipeClient.SetState` が購読側の例外を捕捉し、警告ログを出すだけにしている | `IpcPipeClient.cs:89-103` |
| STA 試験の妥当性 | 妥当。同期コンテキストを null にした STA スレッドで生成し、メッセージポンプ（`Application.Run`）を回したまま、背景スレッドから通知して表示が反映されることを確認している。Dispose 後の通知と、5秒のタイムアウトによる安全装置もある。例外を投げる購読者がいても Ping/Pong が続くことは、実 Pipe で確認している | `IpcRealPipeTests.cs:380-452`、`454-488` |

### L-01 Ping 競合：**解消**

- ロックを取得できなかった場合は `SkippedBusy` を返し、`Failed` とは区別している（`IpcPipeServer.cs:496-497`）。
- 定期 Ping のループが切断するのは `Failed` の場合だけ（同:404-409）。
- 実際の通信失敗（EOF、pong の不一致、プロトコル違反、タイムアウト、I/O エラー、WTS の不適合）は、従来どおり `Failed` として接続を閉じる（同:466-554）。
- 試験では、ロックを保持したまま定期周期を3回以上過ぎても世代が維持された（`IpcRealPipeTests.cs:490-536`）。

### L-02 Pipe 所有権：**解消（ただし再確保判定に小さな競合窓が残る → N-01）**

| 確認項目 | 結果 |
|---|---|
| `TrackedPipe` のハンドル管理 | 生成が成功した後にだけ加算し（`IpcPipeServer.cs:163-167`）、`Interlocked.Exchange` で一度だけ減算する（同:646-653）。二重 Dispose があっても数がずれることはない |
| 所有権の移り変わり | 待機中 → 待受中 → 受付済み（ハンドシェイク処理）→ `ActiveConnection` と移る間、どの経路でも最後に Dispose する主体は1つに決まる。ハンドシェイクが失敗した場合は `TrySendErrorAndCloseAsync` か finally のどちらかで閉じ、重複しても無害。昇格した後は `ActiveConnection.CancelAndDisposePipe` で閉じる。漏れ・二重解放とも見当たらない |
| 保持数0での排他再確保 | 待機インスタンスがなく、保持数が0のときに `firstInstance: true` で作る（同:186-195）。通常の受付直後の補充は、受付済みハンドルを保持したまま `false` で作るので、名前を手放すことはない（同:261） |
| 第三者パイプへの参加 | 排他再確保で `PipeNameConflictException` か `UnauthorizedAccessException` が発生しても、`false` へフォールバックせずに停止する（同:196-211）。試験 Case B で確認した |
| 再確保失敗時の停止 | `_started=false` にして `ServerFaulted("IPC_DISABLED_PIPE_CONFLICT")` を発行し、受付ループを抜ける。ホスト側は IPC だけを Disabled にし、Service は継続する（`PipeIpcHostedService.cs:116-120`） |
| `_listeningPipe` と停止 | 待受中のインスタンスをロックの中で登録し、`StopAsync` が取り出して Dispose することで `WaitForConnectionAsync` を確実に終わらせる（同:120-130、233-246）。キャンセル済みの場合の登録抑止もある |
| `ServerFaulted` による競合・デッドロック | ロックを解放した後に発行している。ハンドラは同期的な代入とログ出力だけで、サーバーを await しない。デッドロックはない。後始末が不完全な点は N-03 に記録する |

### L-06 IPC 初期化例外：**解消（ただし背景処理では「停止」まで至らない → N-02）**

- `new IpcPipeServer`、イベントの購読、`StartAsync` を1つの try にまとめた（`PipeIpcHostedService.cs:93-139`）。
- 想定した例外は IPC だけを縮退させ、Service は継続する。T16 では、`/health` が 200 を返し続けることを確認した。
- フィルタは `IpcSecurityInvariantException` を除外しており、偽装の復帰失敗を縮退として扱って握り潰すことはない（同:133-134）。
- ただし、`IpcSecurityInvariantException` を送出する唯一の箇所はハンドシェイク中の検証（`SessionVerification.cs:200`）で、これは背景タスクの中でしか実行されない。`StartAsync` の経路では到達しないので、上記の除外は現状では予防的な意味しかない。背景処理での扱いは N-02 に記録する。

---

## 3. L-03・L-07 文書確認

- **L-03：解消**。`phase1-1-ipc-implementation-report.md:86-87` で、接続確立時の確認（LUID は0でないことの確認と記録）と、接続後の再検証（WTS だけ）を分けて書いている。「Logon LUID の再取得・再照合は未実装」と明記しており、実装を超える主張はない。
- **L-07：解消**。同:118 で、`SameUserRealTokenVerifier` は試験用の補助クラスであること、本番の `WindowsClientConnectionVerifier` 全体（偽装復帰の検証を含む）とクロスアカウントの挙動は実機スモークの対象であることを明記している。同:146 の残存項目とも整合する。
- 軽微な表現の差（ブロッカーではない）：同:83 の「未復帰時は例外停止」と、Round 2 実装報告の L-06 欄の「握り潰さず伝播」は、実際の動作（N-02：その接続を拒否してエラーログを出し、サーバーは継続する）より強く読める。次に文書を更新する際の訂正を推奨する。

---

## 4. 新規指摘

CRITICAL / HIGH / MEDIUM：**なし**。

| ID | 重要度 | 箇所 | 内容・発生条件・影響 | 最小修正案 |
|---|---|---|---|---|
| N-01 | LOW | `IpcPipeServer.cs:183-195`、`646-653` | **再確保の判定に TOCTOU が残る**。`TrackedPipe.Dispose` はハンドルを閉じてから加算数を減らす。また、判定（ロック内）と生成（ロック外）が分かれている。<br>発生条件：受付直後の待機インスタンス補充が失敗したうえで、受付済みハンドルが閉じる瞬間（閉じてから減算するまでの間、または判定から生成までの間）が重なること。このとき、保持数は実質0なのに `firstInstance:false` で生成し、第三者が先に作った同名パイプに参加しうる。<br>影響：窓はマイクロ秒単位で、待機インスタンスの生成失敗という前提も重なる。Tray 側のサーバー PID と SCM の照合、Service 側のクライアント検証が残るので、なりすましには至らず、DoS にとどまる。Round 1 の L-02 と比べて大幅に縮小している | `_onDisposed` の中で、ロックを取ったまま `Stream.Dispose` と減算を行う。保持数0の判定と `CreateTrackedPipe` を同じロックの中で行う |
| N-02 | LOW | `IpcPipeServer.cs:424-428`、`SessionVerification.cs:195-201` | **背景処理で偽装の復帰失敗が起きても、IPC は停止しない**。`IpcSecurityInvariantException` は `HandleAcceptedConnectionAsync` の汎用 catch で `INTERNAL_ERROR` になり、その接続を拒否してログを出した後、サーバーは受付を続ける。偽装が残ったスレッドプールのスレッドもそのまま再利用される。<br>影響：偽装は Identification レベルなので、権限の昇格には使えない（フェイルクローズ側に倒れる）。`RevertToSelf` の失敗自体も、現実にはほぼ起こらない。要求「バックグラウンドでも安全な停止・失効」のうち、失効（接続拒否）は満たすが、停止は満たさない | 汎用 catch の前に `catch (IpcSecurityInvariantException)` を置き、IPC を停止する（`ServerFaulted("IPC_DISABLED_SECURITY_INVARIANT")` を発行し、受付ループをキャンセルする）。必要なら `Environment.FailFast` を検討する |
| N-03 | LOW | `IpcPipeServer.cs:200`、`209`、`114-115`、`PipeIpcHostedService.cs:116-120` | **ServerFaulted の後の後始末が不完全**。故障時に `_started=false` にするので、その後の `StopAsync` は先頭で即座に戻り、`_cts` の Dispose も残った `_clientTasks` の待機も行わない。ホスト側は `_server=null` にするだけで DisposeAsync を呼ばない。<br>また、故障が `server.StartAsync` から `_server = server`（`PipeIpcHostedService.cs:122-125`）までの間に起きると、状態表示が Listening に戻りうる（L-05 と同類で、表示だけの問題）。<br>影響：故障時点では保持ハンドルが0なので、パイプやアクティブ接続が漏れることはない。漏れるのは CTS 1個程度で、機能にもセキュリティにも影響しない | 故障経路では `_started` を下ろさず、`_faulted` フラグを別に持つ。`StopAsync` は `_cts` の後始末を常に行う |

これらはいずれも申し送りで足り、スモーク移行の条件にはしない。

---

## 5. 自動試験・ビルド結果（本レビューで再実行）

- SDK `10.0.405`（global.json で固定）。副作用抑制の環境変数（`DOTNET_CLI_TELEMETRY_OPTOUT`、`DOTNET_NOLOGO`、`DOTNET_SKIP_FIRST_TIME_EXPERIENCE`、`DOTNET_GENERATE_ASPNET_CERTIFICATE=false`、`DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`）を設定した
- `dotnet restore AgentConnector.slnx --locked-mode`：成功（ロックファイルとの差異なし）
- `dotnet build AgentConnector.slnx -c Release --no-restore`：**警告0、エラー0**
- `dotnet test AgentConnector.slnx -c Release --no-build --no-restore --blame-hang-timeout 60s`：**55/55 成功**
  - `AgentConnector.Service.Tests`：21/21
  - `AgentConnector.Ipc.Tests`：34/34
  - 失敗0、スキップ0
- 実装報告の数値（Release ビルドで警告0、55/55）と一致した。反復試験は行っていない。

---

## 6. 実機スモーク試験への移行：**可**

Round 1 で移行の前提とした必須修正（M-01、M-02）は解消した。新規指摘はすべて LOW で、スモークの実施や結果の解釈を妨げない。

スモーク試験での確認項目（従来の項目に加えたもの）：
- Pipe の実所有者の SID と、OWNER RIGHTS の ACE を含む DACL の実際の値（`S-1-5-19` だった場合でも、WRITE_DAC が取れないこと）
- 本番の `WindowsClientConnectionVerifier` 全体の動作と、偽装の復帰
- Tray の状態表示が、UI スレッドで更新されていること（デバッガを接続した状態で Cross-thread 例外が出ないこと）

---

## 7. 残存事項

- **新規 LOW**：N-01（再確保判定の競合窓）、N-02（背景処理での不変条件違反時に停止しない）、N-03（故障後の後始末）。文書表現の訂正（§3）
- **申し送りの継続**：L-04、L-05、L-08、RequiredPrivileges による特権の最小化、マルチユーザー/RDP 対応、同一ユーザー内の信頼境界（承認済み）
- **実機で未検証**：LocalService と Service SID（`SERVICE_SID_TYPE_UNRESTRICTED`）での疎通、設定ファイルへの実効アクセス、WTS の実効権限、非昇格の SCM 照会、クロスアカウントでの拒否、ログオフと再ログオン、Pipe の実所有者
- **Phase 0 の EX-01〜EX-07**：状態を維持する。EX-01/EX-02 の正式リリース必須ゲートも維持する

---

## 8. 作業中の変更の有無

- 製品コード、試験コード、既存の文書は**変更していない**。commit、push、merge、実サービスの登録、OS 設定や ACL の変更、実機スモーク試験は行っていない。HEAD は `eedb837` のまま。
- 作成した文書は以下の2件だけ（どちらも未追跡で、未コミット）。
  - `docs/phase1-1-ipc-independent-review.md`（Round 1 原本を無改変で保存）
  - `docs/phase1-1-ipc-round2-independent-review.md`（本書）
- ビルド生成物は、gitignore 対象の `bin/` と `obj/` に出力された。新しい検証ツールやスクラッチスクリプトは作っていない。
