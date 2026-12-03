# Playtest 共通機能の移植契約

2026-12-03 時点の [Playtest main](https://github.com/gua-project/gua-playtest/tree/a004200e795771193f12d92106aef195963f34e9) と [Cloud main](https://github.com/gua-project/gua-cloud/tree/8f4bd86a80625a76ab17283ea95d54fb717ca151) を基準にする。以下の移植先は後続 Issue の実装契約である。ローカル実行は Cloud アカウントなしで完結する。全体の順序は [QA #1](https://github.com/gua-project/gua-qa/issues/1)、この契約の受入条件は [QA #3](https://github.com/gua-project/gua-qa/issues/3) に従う。

## ソースとテストの移植表

表の CLI は `src/Gua.Playtest.Cli`、Preparation は `src/Gua.Playtest.Runner/Preparation`。テスト名は原則 `tests/Gua.Playtest.Foundation.Tests` のファイル名（拡張子 .cs は省略）。混在するファイルは表の責務単位で分ける。

| 移植元ファイル・型 | QA の所有者と引き取る処理 | Playtest に残す処理・回帰試験 |
| --- | --- | --- |
| CLI/GitSourceCommand.cs、BuildCommand.cs の BuildConfig・IBuildProvider | Gua.Execution が固定 SHA のソース準備、ビルド制限時間、出力取得を担当。GitSourceTests、BuildCommandTests の共通ケースを移す | ゲーム用プロファイルからの呼び出し |
| 同ファイルの GodotWindowsBuildProvider・CustomBuildProvider | Gua.Execution.Godot が Windows の Godot export と game.exe の確認、Gua.Execution.Custom がローカルで承認した executable と引数配列を担当。Provider ごとに BuildCommandTests を分割 | サンプルの preset とゲーム固有コマンド。Unity 専用 Provider と CI 成果物取得は QA #6 の追加実装 |
| CLI/PipelineCommand.cs、EffectiveExecution.cs、PipelineUpload.cs | Gua.QA.Runner が test-only / build-test / build-deploy-test の段階と失敗時の中断を制御。ソース、ビルド、配布は Execution に委譲。PipelineTests から順序・失敗・既存成果物利用を移す | observe/replay の引数、Environment への実行値の適用、CLI 結果から送信可能な Run を作る処理 |
| Preparation/PreparationContracts.cs の HostMode・LaunchCommand・IProcessLauncher・IOwnedProcess、SystemProcessLauncher.cs、LocalToolProcess.cs、DeploymentProviders.cs、HostPreparation.cs | Gua.Execution が launch/attach、所有プロセスの終了、タイムアウト、キャンセル、解放を担当。attach した既存プロセスは呼び出し元の所有。PreparationTests・OwnedProviderTaskTests の所有権ケースと ProcessProbe を使用 | PlayMode、Planner、Scenario の前提確認、PreparedHost の観測 feed、NavigationPreparation.cs、ProcessObservationFeed.cs は Playtest Runner。ゲーム開始境界と Replay の試験を維持 |
| Preparation/IosDeviceDeployment.cs、DeviceReservation.cs、CLI/IosDeviceCommand.cs、IosDeviceRegistry.cs、RuntimeKeychain.cs | Gua.Execution が端末予約、CoreDevice UUID、署名済み app 配置、端末名と接続先・期待ビルド・鍵参照を管理。Gua.QA.Cli が選択・更新を受け持つ。IosDeviceTests の複数台、更新失敗、予約解放を移す | 名前から Environment と結果出力先を解決し Scenario を開始するアダプター。既存 UUID・明示プロファイル指定も試験 |
| CLI/RuntimeNetworkCommand.cs、RuntimeRunTarget.cs、ReadyConnection.cs、GuaObservationConnection.cs、WindowsBridgeOwner.cs、GuaIntegration/RuntimeNetworkObservation.cs | Execution に認証済み接続の生成、WS/WSS 検証、到達性、期待ビルド照合と所有リソース解放を抽出。RuntimeNetworkTests・ReadyConnectionTests の該当ケースを移す | 観測・入力の権限、購読、ゲーム状態への変換。Bridge.Tests の RuntimeNetworkBuildTests と観測シナリオで接続互換性を検証 |
| CLI/CloudCredentialCommand.cs、CloudRegistration.cs、CloudDelivery.cs | Gua.Cloud.Client に登録資格情報の保管・取得、トークン交換、HTTP 通信を集約。CloudCredentialTests で保存先の分離と失効時の扱いを検証 | CLI の互換入口、Playtest 結果のフィールド選別 |
| CLI/HeadlessRunner.cs の Lease・Receipt、ProfileCommand.cs | Gua.Execution.Cloud が claim、heartbeat、完了、再送記録を扱い、Gua.QA.Runner が登録済みプロファイルと端末を解決して起動。HeadlessRunnerTests・ProfileCommandTests を分割 | Scenario の選択、終了結果の解釈、実 Run との照合。手動 Job の統合試験を維持 |
| CLI/CloudOutbox.cs、CloudDelivery.cs、PipelineUpload.cs | 永続キュー、送信状態、再送は Gua.Reporting.Cloud に移す段階で Gua.Cloud.Client を利用。CloudOutboxTests の再起動・重複送信ケースを移す | Playtest 固有のサマリー組み立てと同意確認。正式対応までは既存 outbox が未送信データを所有 |
| Core/Contracts/ContractDocuments.cs、Core/Assertions、Runner/Conditions・Exploration・Planning・Replay、CLI/ObservationRunCommand.cs・ReplayRunCommand.cs、GuaIntegration/GuaRunArtifactWriter.cs | テストアダプターから開始・終了・成果物参照を受け取る | Goal、Scenario、Game State、行動選択、Replay、Trace と詳細結果は Playtest が所有。Contracts.Tests、ExploreTests、ReplayTests、ReplayRuntimeTests、GuildHerbTests を維持 |

## 設定・ライセンス

| 移植元 | QA への引き継ぎ | 残置・更新 |
| --- | --- | --- |
| build 設定の provider / executable / arguments / preset / stateDirectory、pipeline の source / build / product / device | QA #9 の版付き gua-qa.json で Provider、ビルド済み入力、ローカル出力、実行プロファイルを表す。許可するルート・コマンドは Runner 管理者が指定 | ゲームリポジトリ側のビルド手順と Scenario パスはアダプター設定に保持 |
| ProfileCommand の profiles.json とポリシー、IosDeviceRegistry の端末名別 JSON、LAN 接続設定 | 管理者が既存のプロファイル ID、端末名、許可範囲を照合して再登録。iOS の登録更新は認証・ビルド照合成功後に確定 | fixtures/contracts/environment.json・scenario.json と fixtures/guild-herb のゲーム定義は Playtest に保持 |
| CloudCredentialCommand の Windows 資格情報、RuntimeKeychain の macOS LAN 共有キー | 同じ origin・project の既存 Cloud 資格情報参照を再利用できる場合は self で照合。保存先が変わる場合は QA で再登録し、旧 Runner の再送を終えてから旧登録を廃止。LAN 鍵は別の鍵参照として解決 | JSON、引数、ログへ秘密を転記しない。Cloud 資格情報を持つのは Runner ホストのみ |
| Playtest のルート、docs/schemas/gua-1.1.1/LICENSE、Planners.Codex/protocol-0.150.1/LICENSE | 調査コミットにはルート LICENSE がない。コード・テストを QA の MIT 配布物へ複製する前に、対象ファイルの権利者と MIT での配布許諾を確認・記録する | Gua スキーマは MIT、Codex プロトコルは Apache-2.0。両スナップショットとライセンスは利用元に残す。個別の表示を Playtest 全体に適用しない |

## Cloud の通信契約

基点は HTTPS の `/api/v1/projects/{project}/runner`。Runner から接続し、会員向け Job 作成、割当、リース、キャンセルの正本は Cloud に置く。API は [Runner 認証](https://github.com/gua-project/gua-cloud/blob/8f4bd86a80625a76ab17283ea95d54fb717ca151/docs/runners.md)、[Job ルート](https://github.com/gua-project/gua-cloud/blob/8f4bd86a80625a76ab17283ea95d54fb717ca151/cloud/http/jobs.ts)、[成果物 API](https://github.com/gua-project/gua-cloud/blob/8f4bd86a80625a76ab17283ea95d54fb717ca151/docs/artifacts.md) に合わせる。

| 操作 | Runner の契約 |
| --- | --- |
| POST token、GET self | 登録資格情報から短命 Bearer を取得する。既定 runner:self、ジョブは jobs:work、結果登録は runs:write。交換で旧トークンが失効するため、同一 Runner の交換と各スコープでの通信を調停する |
| POST claim | ローカルで承認した profileIds と対応能力を申告。204 は待機、200 は jobId・attemptId・profileId を保存する。同じ割当の再受信でプロセスを重複起動しない |
| POST jobs/{jobId}/attempts/{attemptId}/heartbeat・complete | heartbeat でリースを維持し、409 または更新不能で期限に達したら所有する実行を停止・解放する。complete は outcome と、CLI 終了かつ登録確認済みの場合のみ runId。同じ完了内容の再送を許し、失効した Attempt の結果を新しい Attempt に付け替えない |
| POST runs、POST artifacts、PUT artifacts/{id}、POST artifacts/{id}/complete | 外部 Run 登録と添付は既存契約を使う。添付は runId・kind・bytes・sha256 で予約し、uploadToken で転送・確定後に Run 登録で参照する。送信対象は規定の JSON サマリーと共有確認済み MP4。ゲーム本体、ソース、ローカルパス、生ログはホストに保持 |

[Playtest #85](https://github.com/gua-project/gua-playtest/issues/85) の端末選択・鍵・予約・配置は QA #4、Scenario 観測は Playtest に属する。[Playtest #88](https://github.com/gua-project/gua-playtest/issues/88) について、調査時の Playtest main は profileIds のみを claim する。[作業ブランチの実装](https://github.com/gua-project/gua-playtest/tree/c8c28a5db75d00bd90579dd92ab2a29895de38a1) は QA #8 で取り込む候補。GitHub ソースを許可したプロファイルだけで supportsGitHubSource を申告し、割当の repository・ref・commitSha を検証して固定 SHA をビルドする。生成 EXE の SHA-256 を照合し、Attempt 固有の実行値をゲームアダプターへ渡す。固定 SHA の手動 Job と異なる二つの自動 Job を別々に回帰検証する。

## 実行 ID と成果物の受け渡し

| 値 | 生成・保持する側 | 消費側の規則 |
| --- | --- | --- |
| runId | Runner がローカル実行開始時に一度だけ確定する。既存 Playtest が発行する場合はその ID を採用する。新規 ID は GUID の N 形式（小文字16進32桁） | 製品の Run、ローカル結果、Reporting Envelope、Cloud 登録で同じ値を使う。送信再試行・再起動でも保持し、別の実行では新規発行 |
| jobId・attemptId | Cloud が発行。Runner が割当と runId の対応を私有状態に永続化 | ローカルのみの実行では両方省略。Cloud の再割当は新しい Attempt。実行前の失敗では架空の製品 Run を登録しない |
| ビルド成果物 | Provider は承認済みローカルルート内の製品パス、起動対象、検証用ハッシュ、取得できる場合は固定 commit SHA を返す | 配布・起動側でルートと対象を検証する。ビルド済み入力も同じ受け渡しを使う。アプリと付属データはローカルまたは許可した端末に置く |
| 結果成果物 | テストアダプターが実行単位の出力ルートに書き終えてから、runId、種別、ルート相対パス、バイト数、SHA-256 を返す | Reporting はルート外参照を拒否し内容を照合する。#11 の Envelope に版、種別、環境、コミット、時刻、状態と参照を格納。製品固有データは別ファイルに保持し、Cloud には許可した添付の ID を渡す |

Runner はテスト結果をローカルに確定してから転送状態を更新する。応答喪失時は保存済みの同じ runId・ペイロードを再送し、Cloud の受理を確認してから Attempt を完了する。転送失敗はテストの合否を変更しない。未完のファイルを完成した成果物として渡さない。

## 切替と検証

1. **移植先でテスト** — QA #4〜#9 で表の処理とテストを移す。偽 Provider で失敗・キャンセル・cleanup、実 Provider でビルド済み入力と起動・終了、ローカル Worker で割当失効・再接続・同一 Run の再送を確認する。
2. **パッケージ公開** — QA #10 で検証済み NuGet を先行公開し、Playtest が復元する版を固定する。
3. **参照切替** — [Playtest #90](https://github.com/gua-project/gua-playtest/issues/90) で Execution、[#91](https://github.com/gua-project/gua-playtest/issues/91) で Cloud の呼び出し元を切り替える。設定と資格情報を照合し、処理中の Attempt と旧 outbox を引き継ぐか旧版で完了させる。
4. **回帰検証** — 既存サンプルで起動・観測・終了・Replay、Mac と登録済み iPhone で配置と Scenario 実行を確認する。scripts/cloud-attempt-integration.mjs の手動 Job と応答喪失後の再起動で Job・Attempt・Run が一対一に対応することを確認し、#88 の自動 Job も検証する。
5. **重複削除** — #90/#91 に削除するファイル・型・設定・置換テストと結果を記録し、切替後の回帰が通った範囲を削除する。Reporting の Playtest 正式対応は [#92](https://github.com/gua-project/gua-playtest/issues/92) で扱う。

**契約策定時の検証** — 上記の固定コミットでソース、テスト、設定、ライセンス表示、Cloud ルートを照合した。Windows で `dotnet test Gua.QA.slnx -c Release` を実行し、パッケージの依存方向テスト 1 件が成功した。実機・Cloud 統合試験は上記の切替時に行う。

## Cloud 接続・認証の移植結果（QA #7）

`Gua.Cloud.Client` は Playtest の通信契約を基に独立実装した。移植元の責務と公開 API の対応は次の通り。

| Playtest の入口 | QA 側の入口 |
| --- | --- |
| CloudCredentialCommand の登録・読取・削除 | `RunnerEndpoint` と `WindowsRunnerCredentials.Store / Read / Forget` |
| CloudRegistration の排他・交換、プロフィールの登録照合 | `RunnerCloudClient.GetSelfAsync` と各操作内部のスコープ別交換 |
| CloudDelivery の Run 送信・受領 ID 照合 | `SubmitRunAsync`。呼び出し元が共有を許可した Run JSON を渡す |
| HeadlessRunner の Job API 通信 | `ClaimAsync / HeartbeatAsync / CompleteAsync`。リース管理と完了再送は [QA #8](https://github.com/gua-project/gua-qa/issues/8) が担当 |

管理者が指定した HTTPS origin と project で `RunnerEndpoint` を作成する。Windows では既存 Playtest の資格情報を同じユーザーで利用できる。初回は権限を指定せず `GetSelfAsync` で登録先を照合する。管理者が承認した Runner ID を固定し、結果送信には `RunnerPermissions.SubmitRuns`、遠隔実行には `RunnerPermissions.WorkJobs` を指定する。既定では両方無効。各操作は応答を受信するまで Playtest と同じ登録ロックを保持する。

資格情報が失効すると HTTP 401 を呼び出し元に返す。管理者が Cloud で更新した登録資格情報を Runner ホストの `Store` で置き換えれば、次の操作から新しい値を使う。`Forget` はローカルの削除で、サーバー側の失効は Cloud の管理画面で行う。他の OS で使用する場合はホストの秘密ストアを読む `IRunnerCredentialSource` を渡す。

Windows の Release テストで資格情報の更新・削除・保存先分離、スコープと Runner ID の照合、失効応答、排他とキャンセル、既存ルートと受領 ID の照合を検証した。通信は模擬 HTTP を使用した。実装は [QA #7](https://github.com/gua-project/gua-qa/issues/7)、パッケージ公開後の参照切替と実 Cloud との統合検証は [Playtest #91](https://github.com/gua-project/gua-playtest/issues/91) で追跡する。
