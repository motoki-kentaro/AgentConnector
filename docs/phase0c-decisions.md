# Phase 0C 以降の決定記録

2026-12-17。根拠はPOのPhase 1A指示書。[Phase 0A](phase0a-technology-assessment.md) と [独立レビュー](phase0b-independent-review.md) は当時の記録として保持する。

## PO確定

- MIT、C# / .NET 10 LTS、SDK 10.0.405。Rust推奨は採用しない。使い捨てPoCを別に作らず製品実装と自動試験、PO受入で検証する。
- Windowsは自動起動Service（Generic Host）とログイン時Tray（WinForms）の2プロセス。Phase 1AのPO最終決裁でLocalServiceを正式採用。後続機能の実効権限は個別に検証する。LocalSystemに自動変更しない。IPCはSystem.IO.PipesによるNamed Pipe方針。
- ASP.NET Core/Kestrel、公式C# MCP SDK、System.Text.Json、Microsoft.Extensions.Logging、P/Invoke等、NAudio、xUnit、Inno Setup。Phase 1AはServiceとその試験のみ。
- Phase 1の12ツールは get_status、get_capabilities、sleep、restart、shutdown、lock_screen、list_apps、launch_app、send_notification、get_volume、set_volume、set_mute。起動は事前登録した固定プロファイル、音量は既定出力のマスターとミュートに限定。今回ツール実装なし。

## 設計統括の暫定案と実装上の選択

Phase 1は単体PCのローカル接続を中心とし、外部公開（Cloudflare Tunnel）、Gateway、Androidは後続工程とする案。外部接続の最終時期はPO判断。今回の公開範囲はIPv4ループバックのGET /healthのみ。8780とサービス識別子は暫定。MCPの認証・認可方式は未決。

## Phase 0Bへの対応

|指摘|Phase 1A時点|
|---|---|
|F-01、15|外部公開の位置付けを上記の案として明示。監査・将来経路は保留|
|F-02|全変更一律の永続化・操作ID前提は採用せず、変更操作導入前に操作別の重複防止を検討|
|F-03、04|未ログオン時のERROR_NOT_READY、サービスSID、SERVICE_REQUIRED_PRIVILEGES_INFO、SeImpersonatePrivilege、電源権の付与・有効化・復元、GPO実効値とIPC ACLは後続。今回は権限変更なし|
|F-05、12|loopback固定、Origin存在時拒否、CORSなし、Host完全一致は本製品の方針として実装・試験|
|F-06、07、08|Tunnel未追跡版・SatelliteのLocalSystem・rmcp版差に依存しない。外部公開時は確定版で再評価|
|F-09|登録アプリの検査強度は起動機能の設計時に再評価|
|F-10|原文で欠番。検証は製品内で実施|
|F-11、13、19|MCP導入時に仕様版、server/discoverのサーバ義務、クライアント任意性、versioning参照と旧版互換を確認|
|F-14、18|再利用粒度と台帳照合の記録を保持。外部製品ソースの転用なし|
|F-16、17|言語はPO決定で解決。10 LTSを選択、11 STSとの終了日比較だけで優劣を主張しない|

## Phase 1A Round 2　PO追加指示

SDK 10.0.405を rollForward=disable、allowPrerelease=false で固定し、不在時は中断。更新は別判断とする。今後も開発・試験用の新しいPowerShellごとに最初のdotnetより前に以下を設定する。CIはworkflow環境で同じ値を使用。ユーザー・システムへの永続化、PATH変更、証明書操作を行わない。

~~~powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
~~~

実行単位で生成先、開始前の状態と終了後の残量を記録する。独立したCLIホームだけでは副作用を防げない。異常な環境変更を検知したら停止し、復旧せずPO報告。整理は自分が新規作成した専用領域だけに限定し、既存キャッシュや他者の出力を変更しない。

[Phase 1A最終報告](phase1a-uat-final-report.md)でPOが例外付き受入を承認した。[例外承認書](phase1a-uat-exception-acceptance.md)の7件を後続へ引き継ぎ、EX-01・EX-02はPhase 1G完了時までに再検証する。両項目の合格はPhase 1正式リリースの必須条件とする。
