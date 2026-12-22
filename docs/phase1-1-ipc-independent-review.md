# Phase 1-1D IPC基盤 独立レビュー

## 1. 総合判定：**PASS WITH NOTES**

CRITICAL・HIGH の指摘はありません。実際の不具合が2件あります（MEDIUM：M-01 パイプ所有者の暗黙権限、M-02 Tray UIスレッドへのマーシャリング）。どちらも1〜数行で直せる内容で、**実機スモーク試験の前に修正すべき**と判断します。それ以外の指摘は LOW です。

## 2. レビュー対象と確認したファイル

- ブランチ `feat/phase1-1-ipc-foundation`、HEAD `eedb837`（レビュー前後で変化なし）
- 変更ファイル：`AgentConnector.slnx`、`Service.csproj`、`ServiceHost.cs`、`ServiceTests.cs`（追加のみ）、`packages.lock.json` ×2
- 新規ファイル（すべて精読）：
  - `src/AgentConnector.Ipc/**`（Interop、PipeSecurityBuilder、ServiceSidHelper、SessionVerification、TargetUserConfig、IpcPipeServer、IpcPipeClient、Protocol 一式、IpcLog）
  - `src/AgentConnector.Service/PipeIpcHostedService.cs`
  - `src/AgentConnector.Tray/**`
  - `tests/AgentConnector.Ipc.Tests/**`
  - `docs/phase1-1-ipc-implementation-report.md`
- 外部NuGet依存の追加はありません（IPC/Tray のロックファイルはプロジェクト参照のみ。試験プロジェクトは既存と同じ xunit 系）

## 3. 指摘事項

### MEDIUM（実際の不具合。スモーク前に修正必須）

**M-01　パイプのDACLに所有者がなく、共有LocalServiceに暗黙の WRITE_DAC が残る**

- **根拠**：`PipeSecurityBuilder.cs:41-57` は所有者を設定していません。そのため実際の記述子は `D:P(D;;…;;;NU)(D;;…;;;AN)(A;;0x100083;;;<user>)(A;;FA;;;S-1-5-80-…)` となり、所有者部分がありません（実測）。所有者はプロセストークンの既定所有者になります。LocalService サービスの場合、これは通常 `S-1-5-19`（共有アカウント）です。
- **実証**：DACLでは ClientAllowedRights しか許可していないパイプに対して、所有者が `ChangePermissions` 付きで接続できました（`scratchpad\t4-pipe-owner.ps1`）。
- **影響**：LocalService で動く他のサービスがパイプのDACLを書き換え、自分に CreateNewInstance や接続権を与えられます。Tray 側のサーバーPID照合と Service 側のクライアントSID照合が残るため、なりすましや誤配送には至りません。ただし DoS とDACL改ざんは可能で、承認済み方針「共有LocalServiceへの不要な許可の不存在」に反します。
- **最小修正**：`security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.OwnerRightsSid,null), PipeAccessRights.ReadPermissions, Allow))` を追加します（暗黙の WRITE_DAC を抑止）。可能なら `SetOwner(serverPrincipalSid)` も設定します。実際の既定所有者がどのSIDになるかは、スモーク試験で確認してください。

**M-02　Tray の UI マーシャリングが働かず、背景スレッドから WinForms を更新している**

- **根拠**：`TrayApplicationContext.cs:15` は、コンストラクタの**最初の行**で `SynchronizationContext.Current` を取得しています。`WindowsFormsSynchronizationContext` は最初の Control（このクラスでは 26行目の `ContextMenuStrip`）を作った時点で設定されるので、取得時点の値は null です（STAスレッドで実測：作成前は空、ContextMenuStrip 作成後に WinForms の同期コンテキストになる）。その結果、`OnClientStateChanged` は `UpdateUi` をスレッドプール上で直接呼びます（47-50行）。
- **影響**：`ToolStripMenuItem.Text` や `NotifyIcon.Text` をUIスレッド以外から変更することになります。デバッガ接続時は Cross-thread 例外になり、その例外は `SetState` を通じてクライアントの通信ループに伝わるので、セッションエラーと再接続を繰り返します。デバッガなしでも、スレッド安全でない更新になります。
- **最小修正**：同期コンテキストの取得を `_contextMenu` 作成後に移します。あるいは `Main` で `SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext())` を設定してから生成します。null だった場合の直接呼び出しは削除します。

### LOW

| ID   | 箇所                                                             | 内容                                                                                                                                                                                                                                                                                                          | 区分                   |
| ---- | ---------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------- |
| L-01 | `IpcPipeServer.cs:431-432`、`346-350`                            | 定期Pingがロック取得に失敗すると `false` を返し、正当な接続を `PING_FAILED` で切断する。`SendPingNowAsync` と同時に走ると**3回中3回、接続が切れた**（`t5-ping-race.ps1`）。本番コードに呼び出し元はない（試験だけ）ので、潜在的な不具合。ロック取得に失敗した場合は「今回のPingを省略」として扱うのが最小修正 | 潜在的な不具合         |
| L-02 | `IpcPipeServer.cs:165-177`、`192-198`                            | 待機中インスタンスがない状態で受付済みの接続も閉じられると、インスタンス数が0になる。その後、`FIRST_PIPE_INSTANCE` を付けずに作り直すため、第三者が先に作ったパイプに参加しうる。相互照合があるので影響はDoSに限られる。保持しているインスタンスが0のときは first フラグで作り直すのが望ましい                | 不具合（影響は小さい） |
| L-03 | `SessionVerification.cs:104-107`、`EvaluateActiveConsoleSession` | Logon LUID は0でないことを確認するだけで、再検証時に照合していない。ログオフでクライアントプロセスが終了するので実害はないが、報告書が「ログオン世代」と書くと実装より強い主張に読める                                                                                                                        | 主張と実装の差         |
| L-04 | `ServiceSidHelper.cs:63-87`                                      | RID 500/501/503/504（Administrator、Guest、DefaultAccount、WDAGUtilityAccount）を対象ユーザーとして受け入れる                                                                                                                                                                                                 | 改善                   |
| L-05 | `PipeIpcHostedService.cs:106-111`                                | `_status` の更新に競合があり、接続中なのに `Listening` と表示されうる（情報表示だけ）                                                                                                                                                                                                                         | 不具合（軽微）         |
| L-06 | `PipeIpcHostedService.cs:92`                                     | `new IpcPipeServer(...)` が try の外にある。現在の入力は定数なので到達しないが、IPCの異常で Service 自体が止まる経路を潜在的に残している                                                                                                                                                                      | 堅牢性                 |
| L-07 | `IpcRealPipeTests.cs:419-435`                                    | コメントは「本番の `WindowsClientConnectionVerifier` を呼ぶ」としているが、実際はロジックを複製している。本番クラスのインパーソネーション復帰検証（finally）は試験されていない                                                                                                                                | 試験の精度             |
| L-08 | `TraySingleInstanceGuard.cs`                                     | 2つ目のインスタンスがハンドルを持ったまま1つ目が異常終了すると、ミューテックスが放棄状態になり、次の起動が「重複」と判定されて誰も常駐しなくなる。まれなケース                                                                                                                                                | 改善                   |

### 設計上受容済みの制約（指摘としない）

- 同一ユーザー・同一セッション内の悪性プロセスは、正当な接続を置き換えたり、ハンドシェイク中のインスタンスを占有したりできる（最大3インスタンス）
- Azure AD ユーザー（`S-1-12-1-…`）は `S-1-5-21` 限定のため対象外になる
- RDP とマルチユーザーはスコープ外

## 4. 重点項目ごとの確認結果（問題なしの要点）

- **4.1 パイプ**
  - 明示DACL：保護あり、NETWORK・ANONYMOUS を拒否、クライアントは `0x100083`（CreateNewInstance なし）
  - `PIPE_REJECT_REMOTE_CLIENTS` と `FIRST_PIPE_INSTANCE`（初回のみ）を正しく使っている
  - P/Invoke：構造体レイアウト、`SetLastError`、`WTSFreeMemory`、`CloseServiceHandle`、SDのピン留めと解放、いずれも適切
  - 指摘は M-01、L-02 のみ
- **4.2 真正性確認**
  - Tray は1バイトも送る前に、SCM の Running 状態、StartName、サーバーのSession 0、サーバーPID と SCM のPIDの一致、照会前後のPID不変を確認している（試験で0バイト送信を実証）
  - Service 側は、最初の読み取り後に Identification レベルのトークンで SID、セッション、昇格、NETWORK、LUID を確認し、さらに WTS で「アクティブなコンソールセッションで、対象ユーザーが一意に存在すること」を確認している
  - インパーソネーション中の処理は同期処理のみで、復帰の検証もある
- **4.3 設定ファイル**
  - 親ディレクトリとファイルの再解析点、継承の保護、所有者が SYSTEM/Administrators、Service SID の書き込み系権限（0x500D0156）の拒否、想定外の許可ACEの拒否、厳格UTF-8、重複プロパティ・未知フィールドの拒否、`allowRdp=false` の強制、SIDの妥当性確認が揃っている
  - 検証後の差し替えには管理者権限が必要なので、許容範囲と判断した
- **4.4 ライフサイクル**
  - 未認証の接続が正当な接続を追い出すことはない（実試験あり）
  - 古い世代の失効、Pingごとの WTS 再検証、Service 停止時の後片付け、失敗時に IPC だけを無効化して Service を継続する動作（T13/T14）を確認した
- **4.5 プロトコル**
  - メッセージは5種に限定、フレーム長は1〜65,536、方向と状態の制約（ハンドシェイク中は hello のみ、接続後は pong の `replyTo` 照合）、UUID形式のID検証が実装されている
  - ログには生のペイロードを出力していない
- **4.6 Tray**
  - セッション単位のミューテックス、終了処理、再接続ループの停止は妥当。指摘は M-02 のみ
- **4.7 回帰**
  - HTTP `/health` の変更はない
  - テスト専用の差し替え口（`PipeStreamFactory`、`ClientVerifier`、`ConfigProtectionValidator`、`RequireServiceSid=false`）は `internal` のオプション経由でしか設定できず、本番の既定値は null または true

## 5. 自動試験の結果

`dotnet restore --locked-mode` を実行した後にビルドしました（警告0、エラー0、SDK 10.0.405、テレメトリ抑止の環境変数あり）。

- `AgentConnector.Service.Tests`：**20/20 成功**（既存17件は変更なし、T13〜T15 は追加）
- `AgentConnector.Ipc.Tests`：**30/30 成功**
- 実際の Windows API を使う試験と、モックを使う試験の区別は、報告書の記載と一致しています。`WindowsServiceAuthenticityVerifier` と、本番の `WindowsClientConnectionVerifier` の全体は自動試験の対象外です（L-07。実機で確認する項目）。

## 6. 実機スモーク試験前の必須修正

1. **M-01**：パイプDACLに OWNER RIGHTS の ACE を追加する（必要に応じて所有者も明示する）
2. **M-02**：Tray の同期コンテキスト取得位置を修正する

L-01〜L-08 は申し送りとし、後続フェーズで対応すれば足ります。

## 7. 残存リスクと申し送り

- **実機で確認する項目**（実装上の不備とはしない）：
  - LocalService ＋ 専用 Service SID でのIPC疎通。UAT時のサービス登録は `SERVICE_SID_TYPE: NONE` だったので、`sc sidtype AgentConnector unrestricted` の適用を確認すること
  - 設定ファイルへの実効アクセス
  - LocalService からの WTS 照会
  - 非昇格の Tray からの SCM 照会
  - 別アカウントでのACLによる拒否
  - ログオフ・再ログイン
  - 上記に加え、**M-01 修正後に、パイプの実際の所有者SIDが何になるか**
- Phase 1-2 以降で要求系のメッセージを追加する場合は、L-01 の「ロックを取れなければ切断する」というパターンを流用しないこと
- EX-01〜EX-07 は引き継ぎ事項のままです（EX-01/EX-02 の正式リリース必須ゲートは維持）

## 8. 作業中の変更の有無

- 製品コード、レビュー対象、Git管理下のファイルは**変更していません**（`git status` はレビュー前と同一。HEAD も変化なし）。commit、push、merge、サービス登録、OS設定・ACLの変更もしていません。
- 副産物は以下だけです。
  - gitignore 対象の `bin/` `obj/` にできたビルド出力
  - 試験中に一時作成して破棄した Named Pipe
  - スクラッチ領域に置いた検証スクリプト：
    - `<TEMP>\claude\<session>\scratchpad\t4-pipe-owner.ps1`
    - `<TEMP>\claude\<session>\scratchpad\t5-ping-race.ps1`

このレビューはまだリポジトリ内のファイルとして保存していません。前回までの慣例どおり `docs/phase1-1-ipc-independent-review.md` として保存する場合は、指示してください。