# Phase 0A　技術比較

2026-12-16。PO決定はWindows Service＋ログイン時Tray、単体12操作、外部Streamable HTTP＋Cloudflare Tunnel、将来の固定Gatewayと宅内Android。以下の権限・IPC・状態遷移・ライブラリは提案。根拠の番号は[ソース台帳](phase0a-oss-survey.md)。

## 技術スタック

[公式Rustリリース](https://api.github.com/repos/rust-lang/rust/releases/latest)の観測値は1.100.1。[.NET公式索引](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/releases-index.json)で11.0.1、10.0.16がactive、9系はEOL。[サポート方針](https://dotnet.microsoft.com/platform/support/policy/dotnet-core)から長期運用は10 LTSを優先。SDK等は台帳の安定タグ候補。mainの機能が全て収録済みかは未検証。

|軸|Rust案|C#案|
|---|---|---|
|サービス・OS|windows-service 0.8.1、windows 0.62.2（3の依存例）、WTS・COM・WinRTのunsafe範囲を限定|[Worker Service](https://learn.microsoft.com/dotnet/core/extensions/windows-service)、AddWindowsService、WinRT・P/Invoke。SCMとの統合が容易|
|HTTP・MCP|Tokio＋Hyper/Tower、必要ならAxum、公式rmcp 3.15.0候補|ASP.NET Core/Kestrel、公式ModelContextProtocol.AspNetCore 2.4.1候補。ミドルウェア・認証を集約しやすい|
|Tray・設定|Memocampus Win32、既存の描画・保存・試験を利用。手動のライフタイム管理が多い|WinForms NotifyIcon＋設定フォーム、必要に応じWPF。0・14のAPI例が豊富|
|配布|MSVC static CRT＋Inno。専用VM不要。WinRT通知の追加依存に注意|[自己完結配布](https://learn.microsoft.com/dotnet/core/deploying/)ではランタイム同梱分が増え、更新を製品側で配信。共有型は導入先のRuntime確認が必要|
|保守・安全性|所有権検査、既存Rust経験・CIが利点。FFI境界、非同期停止、DLL探索をレビュー|管理メモリと標準DI、GUI保守が利点。ネイティブハンドル、反射とトリミング、公開ルート管理が残る|

第一候補はRust。理由は既存HTTP拒否試験、Tray、PE検査を同じ言語・配布工程で活用でき、SCMも既製部品があるため。通知登録やCOMの工数、アクセシビリティ、更新の容易さで差が出たら.NET 10へ。双方を同条件で署名後サイズ、導入容量、アイドル時メモリ、停止時間、更新失敗時復元で比較する。実測なし。周辺依存の最新パッチ、サポート期間、対象Windowsビルドは固定時に再照合する。

## サービス権限と管理

**LocalSystemなしで成立する見込みがある。** Microsoftの[LocalService](https://learn.microsoft.com/windows/win32/services/localservice-account)はローカル低権限、ネットワークでは匿名、[NetworkService](https://learn.microsoft.com/windows/win32/services/networkservice-account)はネットワークでコンピューター資格を提示。両方にSE_SHUTDOWN_NAMEが無効状態で列挙される。HTTPの受信・アプリ独自のTLS認証にドメイン上のコンピューター資格は原則不要と見る。ポート、証明書秘密鍵ACL、端末ポリシーは要実証。

- 第一試験はLocalService＋[サービスSID](https://learn.microsoft.com/windows/win32/api/winsvc/ns-winsvc-service_sid_info)。共有アカウント全体に書込権を付けずSIDで状態・鍵・Pipeを限定。restricted SIDは二重のアクセス検査を考慮。共有アカウントでの分離不足なら[仮想アカウント](https://learn.microsoft.com/windows-server/identity/ad-ds/manage/understand-service-accounts) NT SERVICE\製品名を比較。個別ID、パスワード自動管理が利点。マシン資格の利用と電源権付与の要否を確認。サービスSIDはアカウント選択とは独立。
- [LocalSystem](https://learn.microsoft.com/windows/win32/services/localsystem-account)は強権限。[WTSQueryUserToken](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsqueryusertoken)はLocalSystemとSeTcbPrivilegeを要求するため使わない。ログイン時に各ユーザー権限のTrayを起動。サービスはプロセス生成を代行しない。
- [AdjustTokenPrivileges](https://learn.microsoft.com/windows/win32/api/securitybaseapi/nf-securitybaseapi-adjusttokenprivileges)は未付与の権利を追加できない。電源処理の専用スレッドで限定トークンを使い、ERROR_NOT_ALL_ASSIGNEDも拒否、必ず復元。実効権限不足時は該当能力を閉じる。共有アカウントへの一括権利追加は避ける。
- [SCM](https://learn.microsoft.com/windows/win32/services/service-configuration-programs)をInnoの導入・更新工程から利用。導入時だけ昇格を想定し、保護済み絶対パス・引用済みImagePath、CreateServiceWでAUTO_START、StartServiceW、QueryServiceStatusExで状態確認。起動時は設定と台帳検証後に受付。変更・停止権は管理者限定。ControlService STOP → HandlerExでSTOP_PENDINGを返し受付停止、キュー取消、実行中を期限付きで収束、監査同期、STOPPED。DeleteServiceはハンドル解放まで削除保留を考慮。更新失敗時は旧バイナリと互換設定に復元。
- [障害復旧](https://learn.microsoft.com/windows/win32/api/winsvc/ns-winsvc-service_failure_actionsw)はChangeServiceConfig2Wで段階的遅延・有限回再起動。設定破損時は受付禁止。操作再実行はしない。正常停止と非ゼロ終了・クラッシュを別試験にする。

## IPCと対象セッション

[対話サービスの制限](https://learn.microsoft.com/windows/win32/services/interactive-services)、[Pipe ACL](https://learn.microsoft.com/windows/win32/ipc/named-pipe-security-and-access-rights)、[CreateNamedPipeW](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-createnamedpipew)、[ローカルRPC](https://learn.microsoft.com/windows/win32/rpc/using-ncalrpc)を基に評価。いずれもSession 0を越える通信候補。自動的なユーザー選択は保証されない。

|方式|相互確認・境界|実装・試験負担|
|---|---|---|
|Named Pipe（推奨）|サービスが作成、ローカル限定、最初のインスタンス確保失敗は停止。明示DACL、接続後にクライアントトークンのSID・ログオンID・SessionId確認。TrayはSCMの稼働PIDとPipeサーバPID・サービスIDを照合|中～高。再接続、先取り、PID再利用、偽装解除、フレーム上限を試験|
|Loopback HTTP|全ユーザーやブラウザから到達し得る。両端の鍵、相互TLS、Host/Origin、ポート先取り対策とセッション対応表が必要|HTTP部品は共通化可能。秘密配布と失効の試験は重い|
|ncalrpc|RPCの認証レベル、セキュリティコールバック、呼出主体のトークン検査。相手サービスのIDも検証|高。IDL・スタブ・FFIと異常終了を保守|

PipeではPIPE_REJECT_REMOTE_CLIENTS、FILE_FLAG_FIRST_PIPE_INSTANCE、ログオンSIDが確定した後の専用経路、個別アクセスビットを検討。GENERIC_WRITEに含まれるインスタンス作成権を渡さない。初回登録は限定メッセージだけ。識別用偽装は即解除し、解除失敗なら処理停止。PID単独や申告SIDを信用しない。同一ユーザー内の悪性プロセスをSIDだけでは区別できない。実行イメージ・署名・保護場所と接続世代の確認、サービス側の独立認可が必要。Trayから渡す内容は応答と限定設定要求だけ。電源や許可追加への汎用RPCは作らない。

[WTS列挙](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsenumeratesessionsw)＋[HandlerEx](https://learn.microsoft.com/windows/win32/api/winsvc/nc-winsvc-lphandler_function_ex)通知で再照合。既定は承認済みの単一アクティブ物理コンソール。高速切替、RDP、切断、ログオフ、ロック、Tray再起動で世代を更新し旧要求を破棄。RDPは明示許可まで除外。状態不明・候補複数時は拒否。別ユーザーへのフォールバックなし。WTS照会権限が不足すればunknownを返す。Tray側でも直前再検査する。

## Phase 1 API表（提案）

S＝サービス、T＝対象ユーザーのTray。未／錠は未ログイン／ロック時の製品方針。可でも個別許可が前提。OS仕様と製品方針を分け、Tの拒否は原則として保守的な選択。電源権はSeShutdownPrivilege。参照番号は実装手法の一部のみ。

|操作|API・権限・担当|未／錠|成功の観測・制約・参考|
|---|---|---|---|
|get_status|S 通常＋WTS照会、GetTickCount64、GetPwrCapabilities、WTSQuerySessionInformationW|可／可|永続PC ID、稼働時間、現在UTCとの差による推定起動時刻。時刻変更、Fast Startup、Modern Standbyに注記。欠測を明示。3|
|get_capabilities|S 自前。ポリシー・権限・Tray状態の積集合|可／可|主体別の許可一覧と一時不可理由。呼出時再検査。10のlist_tools|
|sleep|S 電源権 SetSuspendState(FALSE,FALSE,FALSE)|可／可|受理後に呼ぶ。失敗・サスペンド通知・復帰を別記録。機種依存。3|
|restart|S 電源権 InitiateSystemShutdownExW、ローカル、force=false、reboot=true|可／可|非ゼロは開始要求。新しい起動の観測を別記録。未保存作業で保留。3の強制方式は除外|
|shutdown|S 同API、reboot=false、理由コード付与|可／可|受理とOS受付を区別。通信断で停止完了を断定しない。0|
|lock_screen|T 通常 LockWorkStation|拒否／既ロックなら変更なし|非同期開始。該当WTSロック通知で確認。既知状態のみno-op|
|list_apps|S 保護済みカタログ照会|既定拒否／拒否|認可済みIDと表示名のみ。パス・引数非公開。0|
|launch_app|T 通常 CreateProcessW、固定lpApplicationName|拒否／拒否|プロセス生成のみ。起動後の初期化は未保証。3のユーザー切替は除外|
|send_notification|T 通常 AppNotificationManager.Show|拒否／拒否|アプリ登録後の投入のみ。集中モード・設定で非表示あり。0・14|
|get_volume|T 通常 COM、GetMasterVolumeLevelScalar＋GetMute|拒否／拒否|両HRESULT成功、既定出力の同一性を確認。0|
|set_volume|T 同、SetMasterVolumeLevelScalar|拒否／拒否|有限0–100を0–1へ変換。同一出力で再読、機器の量子化を許容。0|
|set_mute|T 同、SetMute(bool)|拒否／拒否|絶対指定、GetMute再読。トグル禁止。0|

根拠は[稼働時間](https://learn.microsoft.com/windows/win32/api/sysinfoapi/nf-sysinfoapi-gettickcount64)、[電源能力](https://learn.microsoft.com/windows/win32/api/powrprof/nf-powrprof-getpwrcapabilities)、[スリープ](https://learn.microsoft.com/windows/win32/api/powrprof/nf-powrprof-setsuspendstate)、[終了要求](https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-initiatesystemshutdownexw)、[ロック](https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-lockworkstation)、[起動](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw)、[通知](https://learn.microsoft.com/windows/apps/develop/notifications/app-notifications/)、[既定出力](https://learn.microsoft.com/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-immdeviceenumerator-getdefaultaudioendpoint)、[EndpointVolume](https://learn.microsoft.com/windows/win32/api/endpointvolume/nn-endpointvolume-iaudioendpointvolume)。音声はeRender・eMultimedia案。デバイス消失時は失敗または結果不明。他デバイスへ再適用しない。

## MCPと操作エンジン

[現行仕様](https://modelcontextprotocol.io/specification/latest)、[2026-07-28 HTTP](https://modelcontextprotocol.io/specification/2026-07-28/basic/transports/streamable-http)、[ライフサイクル](https://modelcontextprotocol.io/specification/2026-07-28/basic/lifecycle)、[ツール](https://modelcontextprotocol.io/specification/latest/server/tools)、[認可](https://modelcontextprotocol.io/specification/latest/basic/authorization)に基づく。

- 単一エンドポイントへPOST、JSONまたは要求単位SSE。現行版はステートレス、server/discoverは任意、プロトコルセッションとLast-Event-ID再開なし。MCP-Protocol-Version、Mcp-Method、tools/callのMcp-Nameを本文と照合。不正Originは403、Host完全一致。旧2025-11-25等のinitialize系を支えるなら明示的に分岐し旧版でも認可を弱めない。Tunnel初回版の任意ヘッダ照合だけでは不足。
- inputSchemaとoutputSchemaに型・範囲・必須・未知フィールド拒否。structuredContentと同義の短文を返す。readOnlyHintは照会4件、電源はdestructiveHint、launch・通知は非冪等。いずれもヒント。業務拒否はisError等で表現し、プロトコル不正やHTTP認証失敗から分離。
- 外部はOAuth 2.1リソースサーバ、保護リソースメタデータ、発行者・audience・期限・scope・失効を検証。汎用トークン転送禁止。MCPとLANは別の資格を検証し、共通エンジンが主体、経路、対象、操作、引数、承認世代を毎回検査。Cloudflareは外部入口に限定。ローカル単体に中央台帳を要求しない。
- 変更操作はクライアントが再利用できる操作IDを要求。JSON-RPC idに依存しない。主体・対象・操作IDを一意予約し、正規化引数と操作種別を固定。同じ内容は保存結果、差異は拒否。新ID乱発にも電源排他と間隔制限。永続化失敗は実行禁止。acceptedと追跡IDを先に返し、猶予後に権限再確認、実行開始を記録しOS呼出し。送信完了は相手の受信保証ではない。切断・クラッシュ時はunknownを保持し自動再実行しない。照会はget_statusの本人限定拡張案。完全なexactly-onceは保証しない。
- Phase 1は内部で自PCのNode IDに固定。将来は許可されたIDを明示、既定宛先やURL入力なし。代表PC停止中は外部不可。端末認証と対象・主体・操作・引数ダイジェスト・期限・nonceを束縛した委任をNodeで検証。Gateway権限とNode許可の積集合。多段転送を禁止。
- [ChatGPT](https://developers.openai.com/apps-sdk/deploy/connect-chatgpt/)の公開HTTP接続、[Codex](https://developers.openai.com/codex/mcp/)のHTTP設定、[Claude Code](https://code.claude.com/docs/en/mcp)のHTTP接続を候補とする。Museは対応版・OAuth・追加ヘッダ不明。各クライアントで発見、OAuth更新、承認表示、操作ID維持、タイムアウト再送、結果表示を実測するまで互換保証なし。

## LANとAndroid（将来）

[DNS-SD](https://www.rfc-editor.org/rfc/rfc6763)、[mDNS](https://www.rfc-editor.org/rfc/rfc6762)、[Android NSD](https://developer.android.com/develop/connectivity/wifi/use-nsd)、[ローカル権限](https://developer.android.com/privacy-and-security/local-network-permission)、[Keystore](https://developer.android.com/privacy-and-security/keystore)、[TLS設定](https://developer.android.com/privacy-and-security/security-config)参照。

1. 起動時は保存済み一覧を先に表示。mDNS/DNS-SDは名前・ポートと複数アドレスを更新可能。UDPブロードキャストはIPv4同一セグメント中心で独自解析・増幅防止が必要。初期はNSD優先、遮断時は手動アドレス・再QR。NICごとのスコープ、到達性、TTLを保持しDHCP変更後も永続ランダムNode IDと鍵を再照合。探索情報だけでは登録しない。
2. Trayで短時間だけQR表示。版・Node ID・候補アドレス・自己署名証明書の公開鍵指紋・短命乱数を含める。HTTPSで初回から照合、PCで端末名と確認コードを承認し一回限り原子的消費。端末別鍵または高エントロピーTokenを発行、PCは公開鍵またはハッシュ、スマホはKeystore鍵で保護。複数スマホを個別失効、PC削除時は双方の残存登録を明示。旧鍵署名付き更新か物理再登録。ピン不一致を無視しない。証明書全体固定は更新負担が高い。
3. WoLは許可NICのMAC・送信先を別保存し、ユーザー操作で該当LANへ送信。休止中に探索できなくても使える。MACは認証不可。ルータ分離、電源状態、UEFI・NIC設定に依存。復帰は認証済み応答で確認。Phase 1 MCPには含めない。
4. Android 16の試行制限、17以降でtarget 37以上のACCESS_LOCAL_NETWORK実行時許可を考慮。NSDシステム選択で狭く許可できる場合も、一括再探索・UDP送信まで保証されない。拒否時は一覧保持・通信停止。Playの[対象API要件](https://developer.android.com/google/play/requirements/target-sdk)、権限説明とデータ開示を配布時に再確認。

|方式|工数・保守の見積り|QR・HTTPS・NSD・WoL|秘密・ピン・配布|
|---|---|---|---|
|Kotlin＋Compose|Android専用なら中、1の部品を活用|CameraX等、OkHttp、NsdManager、DatagramSocket|Keystoreと検証器を直接扱えPlay向き|
|Flutter|画面共通化に有利、ネイティブ境界分増加|QRプラグイン、Dart HTTP/UDP、NSDはプラグインかチャネル|鍵・ピン・権限連携を監査、Play可|
|React Native|JS経験次第、モジュール追随が必要|カメラ、NSD、UDPをネイティブ連携|Keystore・TLSをネイティブ側に集約、Play可|
|PWA|画面は軽いが全要件の充足困難|カメラとfetchは条件付き、生UDP・自由なNSD不可|独自証明書検証が困難、Play包装でも制限が残る|

後三者は技術的見積りで、個別プラグイン版・権限実機試験は未確認。[Flutter連携](https://docs.flutter.dev/platform-integration/platform-channels)、[React Native連携](https://reactnative.dev/docs/native-platform)、[Web UDPの限定範囲](https://developer.chrome.com/docs/capabilities/direct-sockets)参照。Android単独ならKotlinを推す。
