# Phase 1-1 完了報告書（IPC基盤・最小Tray）

**総合判定：PASS WITH ACCEPTED EXCEPTIONS（PO最終決裁）**

- 決裁日：2026-12-22 JST
- 対象ブランチ：`feat/phase1-1-ipc-foundation`（基点 `main`：`eedb83773559f918713508dbe1777f9de4c78be2`）
- SDK / ターゲット：.NET `10.0.405` / `net10.0-windows`（追加外部 NuGet 依存：0件）
- 関連文書：
  - [実装契約および試験報告書（Round 1）](phase1-1-ipc-implementation-report.md)
  - [独立レビュー報告書（Round 1）](phase1-1-ipc-independent-review.md)
  - [独立レビュー指摘対応報告書（Round 2）](phase1-1-ipc-round2-implementation-report.md)
  - [最終限定差分レビュー報告書（Round 2）](phase1-1-ipc-round2-independent-review.md)

POは例外付き受入によりPhase 1-1の完了を決裁した。Phase 1Aから継承した例外（EX-01〜EX-07）および本フェーズの未検証事項・残存LOW指摘はいずれも未検証・未解決のまま維持し、後続工程および正式リリース判断へ引き継ぐ。

---

## 1. 受入結果サマリ

|項目|結果|
|---|---|
|Releaseビルド|警告 0・エラー 0（`dotnet restore --locked-mode` 成功、追加外部 NuGet 依存 0件）|
|自動試験|**55/55 PASS**（`AgentConnector.Service.Tests`: 21/21、`AgentConnector.Ipc.Tests`: 34/34）|
|独立レビュー|Round 1（`PASS WITH NOTES`: CRITICAL 0 / HIGH 0 / MEDIUM 2 / LOW 8）および Round 2 限定差分（`PASS WITH NOTES`: CRITICAL/HIGH/MEDIUM 0、新規 LOW 3: N-01〜N-03）完了|
|実機IPC疎通|`LocalService`（`SERVICE_SID_TYPE_UNRESTRICTED`）と非昇格 WinForms Tray 間の実機 IPC 通信成立を確認（UAT-01/02/03/04/05/07/08 確認済み）|
|偽Pipe拒否|**PASS**（UAT-11：`hello` 送信前に 0 バイトで即 EOF 切断）|
|実機試験資産の撤去|正常完了（今回作成したスモーク試験資産のみ撤去、Phase 1A 残置資産には非接触）|

※本報告は既実施のビルド・自動試験・独立レビュー・最小実機スモーク試験・ログ限定分析および PO 決裁に基づく要約である。決裁反映にあたり、追加実装・再レビュー・再 UAT は行っていない。

---

## 2. 未検証事項

| ID | 内容 | 対応期限 |
|---|---|---|
| UAT-06 | 実機Ping/Pong継続 | 後続IPC操作機能の実機試験時 |
| UAT-09 | Service再起動後のTray自動再接続 | 後続IPC操作機能の実機試験時 |
| UAT-10 | 実Pipe所有者・DACL | 正式リリース前 |
| UAT-12 | 別ユーザーからの接続拒否 | 正式リリース前 |
| UAT-13 | ログオフ・再ログイン | 正式リリース前 |

### UAT-06 / UAT-09 に関する記録

- 実機スモーク試験において、2回目の接続（`22:14:46.279`）から約 15.3 秒後（`22:15:01.570`）に `IPC_CLIENT_DISCONNECTED`（`Reason=IO_ERROR`）が記録され、`Restart-Service` 後の新プロセス（`IPC_SERVER_STARTED` 記録あり）ではクライアント接続・拒否・エラーがいずれも 0 件で `UAT-09 NOT CONFIRMED` となった。
- **POの記憶では2回目のTrayも終了した可能性があるが、確定情報ではない。**
- 既存 Application イベントログおよび製品コードからは、`IO_ERROR` 発生時点および `Restart-Service` 実行時点の Tray 稼働状態を確定できないため、**`IO_ERROR` を製品不具合とも正常終了とも断定しない**。UAT-06 および UAT-09 はともに未検証・未確定として扱い、後続 IPC 操作機能の実機試験時に確認する。

---

## 3. 引継ぎ事項（例外・残存指摘）

### 3.1 Phase 1A 継承例外（EX-01〜EX-07）

[Phase 1A 例外承認書](phase1a-uat-exception-acceptance.md) の **EX-01〜EX-07** はすべて状態を維持して引き継ぐ。

- **EX-01（TCP公開範囲未検証）・EX-02（TCP解放・復元未検証）** は **Phase 1G 完了時まで**の Phase 1 正式リリース必須ゲートとして引き続き維持する。
- EX-06 / EX-07 の残置資産には本フェーズでも一切変更・再利用を行っていない。

### 3.2 独立レビュー残存 LOW 指摘・後続申し送り

|区分|ID / 項目|内容・引継ぎ条件|
|---|---|---|
|Round 1 残存 LOW|L-04 / L-05 / L-08|組み込みアカウント SID の扱い、IPC 状態表示の競合、Mutex のまれな競合（申し送り継続）|
|Round 2 新規 LOW|N-01|再確保判定に残る TOCTOU 競合窓（申し送り継続）|
|Round 2 新規 LOW|**N-02**|**背景処理での偽装復帰失敗（`IpcSecurityInvariantException`）の例外処理。現在は当該接続を拒否・ログ出力してサーバーは継続する。実際の IPC 操作機能を追加する前の必須対応とする。**|
|Round 2 新規 LOW|N-03|`ServerFaulted` 後の後始末不完全（申し送り継続）|
|文書表現|Round 2 レビュー §3|Round 1 実装報告・Round 2 実装報告における偽装未復帰時の表現を N-02 の実挙動に合わせて次回更新時に整理|
|設計上の延期事項|`SERVICE_REQUIRED_PRIVILEGES_INFO` / マルチユーザー・RDP|特権最小化および本格マルチユーザー・RDP 対応は後続または非スコープとして維持|

---

## 4. 公開リポジトリへの収録方針

- 公開リポジトリへのコミットにあたり、製品コード・試験コード・設計文書・レビュー原本・本完了報告書を対象とした。
- `docs/phase1-1-ipc-implementation-report.md`、`docs/phase1-1-ipc-independent-review.md`、`docs/phase1-1-ipc-round2-independent-review.md` に含まれていたローカル環境パス（`%TEMP%` 配下パスおよびローカル作業ディレクトリパス）のみを匿名化した。
- 実機固有情報（端末名・ユーザー名・ユーザー SID・外部パス等）を含むスモーク試験手順書、ビルド成果物、一時ファイル、外部 UAT 作業資産はコミット対象外とした。
