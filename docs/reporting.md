# Playtest から Reporting を使う

[Playtest #92](https://github.com/gua-project/gua-playtest/issues/92) ／ [QA #57](https://github.com/gua-project/gua-qa/issues/57) ／ [Playtest の移行と検証結果](https://github.com/gua-project/gua-playtest/pull/129)

## バージョンと復元

QA [1.0.1](https://github.com/gua-project/gua-qa/releases/tag/gua-qa-v1.0.1) から [Gua.Reporting](https://www.nuget.org/packages/Gua.Reporting/1.0.1) で4文書の照合・保存、[Gua.Reporting.Cloud](https://www.nuget.org/packages/Gua.Reporting.Cloud/1.0.1) で Run の永続化・再送ができます。[Playtest の CLI](https://github.com/gua-project/gua-playtest/blob/29b2d8a3116c82f4bd85d38af100ccca01ace9a7/src/Gua.Playtest.Cli/Gua.Playtest.Cli.csproj) もこの版を使います。録画と Checkpoint の追加 API はこのソースからビルドしてください。

[公開順](../scripts/phase1-packages.txt) は Gua.Cloud.Client、Gua.Reporting、Gua.Reporting.Cloud です。タグ `gua-qa-vX.Y.Z` で3件の版をそろえます。Gua.Reporting は単独で使えます。Gua.Reporting.Cloud は前の2件に依存します。

.NET 10 SDK があれば、次の手順で保存から再送の許可確認まで試せます。

~~~sh
dotnet new console -n ReportingDemo -f net10.0
cd ReportingDemo
dotnet add package Gua.Reporting.Cloud --version "[1.0.1]"
~~~

[実行例](../tests/Reporting.Consumer.cs) を `Program.cs` として保存し、`dotnet run` を実行します。`Reporting consumer passed.` が表示されれば成功です。架空の4文書を保存し、キューを開き直して送信同意を撤回した場合を試します。認証情報の取得も Run の送信も行いません。QA のチェックアウトや CLI は不要です。

### 公開版と開発版の差分

| 利用元 | 利用できる機能 |
| --- | --- |
| NuGet.org 1.0.1（[#59](https://github.com/gua-project/gua-qa/pull/59)） | 4文書の参照照合、結果を保持した保存、転送状態、RunOutbox の PrepareSummary、PendingSummaryIds、SendSummaryAsync |
| [main 562c29e](https://github.com/gua-project/gua-qa/commit/562c29e2c190dd585e1eccc605860f6b412a51cf)（[#61](https://github.com/gua-project/gua-qa/pull/61)・[#64](https://github.com/gua-project/gua-qa/pull/64)） | 文書内の Run ID、録画・時刻索引・履歴の検証と承認済み転送、PlaytestProgressV1 の共有検証 |
| この開発版 | 型付き ReadPlaytestSnapshotAsync、音声の有無、録画なしのビルド・環境照合。1.1.0-local.62 は検証用の版番号 |

公開版と開発版を比較するには、QA のルートで以下を実行します。[復元スクリプト](../scripts/Test-ReportingPackages.ps1) は毎回新しいプロジェクトと空のパッケージキャッシュを作り、HTTP キャッシュを使わずに依存3件の ID と版を照合します。開発版では `REPORTING_WITH_PROGRESS` も有効にします。

~~~powershell
dotnet pack Gua.QA.slnx -c Release -p:Version=1.1.0-local.62 -o artifacts/feed
./scripts/Test-ReportingPackages.ps1 -Source (Resolve-Path artifacts/feed) -Version 1.1.0-local.62
./scripts/Test-ReportingPackages.ps1 -Version 1.0.1
~~~

## 既存 Run の保存と送信

`runsDirectory/<runId>` に保存済みの4文書と artifacts.json を置き、Runner 専用の書き込み領域を stateDirectory に指定します。次は組み込み側の処理例です。envelope の TestType は playtest、Artifacts は空配列にします。判定、終了値、環境は Playtest が確定します。

~~~csharp
var report = new LocalReport(runsDirectory, envelope.RunId);
await report.SavePlaytestAsync(envelope, token);
await report.SaveTransferAsync(TransferStatus.LocalOnly, token);
if (!policy.Enabled) return;

var queue = new RunOutbox(stateDirectory, runsDirectory);
queue.PrepareSummary(summary, client.RegistrationKey, policyKey);
await queue.SendSummaryAsync(envelope.RunId, client, AuthorizeAsync, token);
~~~

- SavePlaytestAsync は run、primary、completion、result の各 playtest-* 種別と対応する .json ファイルを照合します。参照の Run ID、相対パス、バイト数、SHA-256 を確認し、envelope.json を一度だけ作ります。元の result.json を保持し、転送状態だけを transfer.json に更新します。プロファイル実行時も Playtest の result.json に記録された判定とアダプターの終了コードを別々に保存します。たとえば判定が `Passed` で後処理が未完了のときは `passed` と終了コード 11 を維持します。各文書の内容と判定の整合性は Playtest が検証します。
- summary は同じ runId を持つ検証済み v1 の JsonElement です。policyKey は同意時のポリシーを識別する秘密を含まない値にします。認証情報を含めないでください。確定後の再登録は拒否されます。添付の承認と転送は ArtifactOutbox で別に行い、Run の送信からは起動しません。
- AuthorizeAsync は保存済み本文、保存時の policyKey、CancellationToken を受け取り、`Task<IAsyncDisposable?>` を返します。送信のたびにポリシーファイルを読み直し、同意、登録先、ポリシーの一致、本文と対象 Run を検証します。許可時は読み取り用に開いたストリーム等を返します。キューは通信終了まで保持してから破棄します。拒否時は呼び出し側でストリームを閉じて null を返すと、通信前に UnauthorizedAccessException になります。転送状態は `Failed` となり、未送信の本文と元の判定は残ります。
- 再起動後は同じディレクトリを指定し、`queue.PendingSummaryIds(client.RegistrationKey)` の各 ID で SendSummaryAsync を呼びます。再試行の間隔は呼び出し側で管理します。応答喪失時は同じ ID と本文を再送するため、受信側も Run ID で重複を処理する必要があります。送信済み記録は削除しません。[再送と同意撤回のテスト](../tests/Gua.Cloud.Client.Tests/QaRunOutboxTests.cs) を参照してください。

## 動画・操作履歴・Game State を保存する

[QA #16](https://github.com/gua-project/gua-qa/issues/16) の追加 API は、このソースからビルドしたパッケージで利用できます。録画や公開可能な項目の選別は [Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) の担当です。[受け渡し仕様と往復試験](review-contract.md)に、マニフェストの形式と実行例があります。

CLI で保存済み Run を扱う場合は [取り込み・承認・再送の手順](playtest-cloud.md) を参照してください。`playtest import` は `SavePlaytestAsync` で4文書と任意の録画を保存します。選択済み進捗があれば `playtest-progress.json` の SHA-256 を `ReportEnvelope.PlaytestProgressSha256` に固定します。未指定ならこのプロパティは出力しません。

4 文書に加えて `artifacts.json` に `playtest-video` と `playtest-timeline` を一組で登録できます。`playtest-actions` と `playtest-states` はそれぞれ任意です。保存方法は上と同じです。追加成果物がない場合は従来の検証を行い、`ReadPlaytestEvidenceAsync` は `null` を返します。

~~~csharp
var evidence = await report.ReadPlaytestEvidenceAsync(token);
if (evidence?.Timeline is { Frames.Count: > 1 })
{
    var frame = evidence.AtFrame(number: 1, radiusUs: 2_000);
    // frame.Frame.RunUs が null なら観測時刻は不明。前後の推定は行わない。
    foreach (var action in frame.Actions)
        Console.WriteLine($"{action.Entry.Name} {action.OffsetUs} µs");
}
~~~

サマリーを共有する場合は、上の `PrepareSummary` の代わりに `await queue.PreparePlaytestSummaryAsync(summary, client.RegistrationKey, policyKey, token)` を使います。呼び出し元が検証した v1 サマリーの Run、Scenario、版、ビルドと環境を追加成果物と照合し、本文を固定します。サマリーと添付の一括承認や CLI の 4 文書のマニフェストでは `report` を `null` とします。サマリー単独の場合は、既存の `report` の受領情報（`sha256` と `bytes` のみ）も指定できます。`SendSummaryAsync` は添付を転送しません。

サマリーと添付を一緒に承認する場合は `await queue.PreparePlaytestDeliveryAsync(summary, client.RegistrationKey, policyKey, approvals, retry, token)` を使います。`approvals` は確認済みの `PlaytestApproval` の一覧です。空のときは動画の申告を省きます。ホスト側で承認した本文と全添付を識別できる `policyKey` を渡してください。CLI は承認ファイルの SHA-256 に `review:` を付けた値をこの経路専用に使います。初回は `retry: false` で両方を検証してから保存します。中断後は `retry: true` で同一のサマリーと承認を確認し、未作成の添付キューを補完できます。その後 `SendSummaryAsync`、添付があれば `SendPlaytestEvidenceAsync` の順に呼び、各段階で現在の承認を再確認します。

## 保存済み Run と到達履歴をローカルで読む

[Playtest #92](https://github.com/gua-project/gua-playtest/issues/92) から、選別済みの `playtestProgress` オブジェクトだけを JsonElement で渡します。省略時は履歴を推測しません。保存済みの envelope と成果物を照合し、指定された履歴の形式・Run・Scenario 版とハッシュを検証します。個々の到達の真偽と参照先の選定は Playtest が担当します。渡した JSON 自体は保存されません。

~~~csharp
var snapshot = await report.ReadPlaytestSnapshotAsync(progress, token);
bool? hasAudio = snapshot.Evidence?.Timeline?.HasAudio;
foreach (var point in snapshot.Progress!.Checkpoints)
{
    Console.WriteLine($"{point.Order} {point.Id} {point.Status} {point.ReachCount}");
    foreach (var reach in point.Reaches)
        Console.WriteLine($"{reach.RunUs} {reach.SyncKey} {reach.Action?.Name} {reach.State?.Name}");
}
~~~

- ローカルでは `approvedForSharing` と `reviewedForSecrets` が false でも読めます。共有には両方が true の投影と、送信ごとの同意確認が必要です。共有時は `PreparePlaytestSummaryAsync` を使います。汎用の `PrepareSummary` は本文を呼び出し側で検証済みの場合に限ります。
- `PlaytestProgress` は `JsonSerializerOptions.Web` で JSON に戻せます。初期成立を含む回数、時刻不明の null、非共有項目による定義順の欠番、`historyOmitted` を保持します。省略した回の時刻や syncKey を生成しません。
- 録画のない Run でも identity があればビルドと環境を照合します。旧 Run で identity がない場合は履歴や添付を関連付けられません。従来の4文書だけの保存と閲覧は継続できます。
- [QA #65](https://github.com/gua-project/gua-qa/issues/65) では比較対象ごとに読み、各 Identity と成果物 ID・ハッシュを保持してください。索引の任意の `hasAudio` は収録側の申告で true は音声あり、false はなし、省略時は不明です。Cloud 用の索引には追加しません。読取処理は録画、外部 AI 送信、課金、解析結果の共有を許可しません。

## 添付の共有許可

Run 登録前に動画のハッシュの共有許可を確認し、サマリーに `"recording":{"status":"pending","videoSha256":"動画のSHA-256"}` を追加します。CLI はプロファイルの `declarePlaytestRecording: true` で申告します。未申告の Run に後から動画は追加できません。利用者の同意を確認し、秘密・個人情報や公開対象外の情報がないことをファイルごとに確認します。承認済みの項目だけを `PlaytestApproval` に渡します。`policyKey` はこの同意の版を識別する非秘密の値です。

~~~csharp
// approved は人が確認した IReadOnlyList<PlaytestApproval>。
await queue.PrepareReviewedPlaytestAsync(envelope.RunId, client.RegistrationKey,
    policyKey, approved, token);
// 再起動後も同じキュー、登録先、許可を使う。Prepare は繰り返さない。
foreach (var id in queue.PendingPlaytestEvidenceIds(client.RegistrationKey))
    await queue.SendPlaytestEvidenceAsync(id, client, AuthorizeEvidenceAsync, token);
~~~

`AuthorizeEvidenceAsync(PlaytestSharingRequest request, CancellationToken token)` は現在の登録先、Run と Scenario、許可の版、承認した項目すべてを照合し、`Task<IAsyncDisposable?>` を返します。各ファイルの送信前と最後の関連付け前に呼ばれます。設定と許可を保持するオブジェクトを返し、拒否時は `null` を返してください。許可の変更や撤回で残りの送信を中断できます。すでに受信したファイルの削除は Cloud の保持・削除規則に従います。

CLI では次の例のような JSON を Runner が管理するディレクトリに保存し、[`--playtest-approval`](cli.ja.md#playtest-の録画と履歴を選んで共有する) に渡します。`stateDirectory/runs` の外に置き、アダプターやゲームから書き換えられないようにします。例は動画と索引のみを承認した場合です。`cloud` は設定の登録先と一致させ、`artifacts` には確認したファイルの実際の ID、バイト数、SHA-256 を指定します。許可ファイルは 16 KiB 以内です。

~~~json
{
  "schemaVersion": 1,
  "runId": "scenario-1",
  "cloud": { "origin": "https://cloud.example/", "project": "demo", "runnerId": "desktop" },
  "policyKey": "review-2026-01",
  "reviewedForSecrets": true,
  "artifacts": [
    {
      "kind": "playtest-video",
      "artifactId": "4917516a-5a51-41df-9663-6c5a10c573ec",
      "bytes": 1697,
      "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
    },
    {
      "kind": "playtest-timeline",
      "artifactId": "b1ee363c-82df-4162-9d0f-a37d47e55afc",
      "bytes": 512,
      "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
    }
  ]
}
~~~

録画がある場合は履歴にも索引の参照が入るため、共有する組には必ず動画と索引の両方を含めます。追加の履歴は省略できます。添付の承認は Run ごとに一度だけ保存します。未承認の項目を後から自動追加しません。`transfer.json` はサマリーの状態です。添付は `playtest-evidence-outbox` で別に管理し、送信済み ID を再利用します。期限切れ、容量超過、キャンセルや通信失敗でも Playtest の結果は書き換えません。

## Checkpoint をサマリーで共有する

[QA #62](https://github.com/gua-project/gua-qa/issues/62) の公開 API では、Playtest が共有を許可した [PlaytestProgressV1](https://github.com/gua-project/gua-cloud/blob/2d990d66d3d119a12ae1a90da60939c849e99c2e/cloud/playtest-contract.ts) を v1 サマリーの `playtestProgress` に設定します。[宝箱 A/B/C の例](../tests/Gua.Cloud.Client.Tests/treasure-run.json) と[再送試験](../tests/Gua.Cloud.Client.Tests/PlaytestProgressTests.cs)を参照してください。保存済み Run を CLI から共有する場合は、取り込み時に Playtest の応答を `--prepared` で指定し、`preview` で `--progress` を選びます。

- ローカルでは4文書に元の判定と履歴を残します。共有用データだけを `await report.ValidatePlaytestProgressAsync(progress, token)` で照合できます。この呼び出しは送信しません。
- 取り込み時に `PlaytestProgressSha256` を固定した場合、進捗を指定すると保存済み `playtest-progress.json` のバイト列とハッシュを確認し、指定された JSON の内容も照合します。オブジェクトのキー順は問いません。表示名、履歴、`syncKey` などの差し替えは拒否します。進捗を共有しない場合は項目ごと省略できます。固定情報がない旧 Run には従来の照合を適用します。
- 共有時は Run ごとに許可された到達点を選び、定義順を維持します。表示名・説明は許可された項目だけに付けます。AI 利用や録画の許可を共有許可に流用せず、機密確認後にだけ `approvedForSharing` と `reviewedForSecrets` を true にします。条件式や objective、生の状態は含めません。
- `PreparePlaytestSummaryAsync` は進捗の有無にかかわらず、選択した項目の形式と保存済みの判定・終了コードを照合します。未定義の項目を含むサマリーはキューに追加できません。検証・保存後は、上記の `SendSummaryAsync` で再送のたびに本文全体の同意を確認します。動画なしでも利用できます。未対応の Cloud が拒否した場合も本文を削らず、同じキューを保持します。
- 動画を共有する場合は、承認済みサマリーの各到達回が索引にも入ります。添付の承認時にこの対応も確認します。索引には機械 ID、runUs、任意の syncKey を使い、表示名を入れません。 同期キーは計測済みのフレーム時刻、または連続する計測の間に限って受け入れます。欠測や収録終了後の到達は、同期キーを付けずに共有できます。

## 切り替え

QA CLI は従来の `run-outbox` とロック、送信済み記録を引き継ぎます。Playtest は [#129](https://github.com/gua-project/gua-playtest/pull/129) で旧 `.pending` から共通の `summary-outbox` への移行に対応しました。[移行手順と検証対応表](https://github.com/gua-project/gua-playtest/blob/29b2d8a3116c82f4bd85d38af100ccca01ace9a7/docs/qa-reporting.md) も参照してください。

1. 旧版の常駐送信を止め、元のユーザー、登録、設定、保存先を維持します。未送信分を処理する前に `organizationId` を追加すると送信先の設定が変わります。
2. 同意が有効な場合は Windows で移行対応版の `gua-playtest cloud-flush --config <設定ファイル> --json` を実行します。旧キューの本文、再送時刻、試行回数を引き継ぎます。`enabled: false` の場合は取り込みも送信も行いません。Headless Job は元の Attempt とリースで再開してください。
3. 送信済み記録を残し、旧ファイルの手動コピーや過去 Run の再登録は避けます。1.0.1 は受理済みの転送状態を復旧するときに再送も許可コールバックの呼び出しも行いません。[Playtest 側の照合](https://github.com/gua-project/gua-playtest/blob/29b2d8a3116c82f4bd85d38af100ccca01ace9a7/src/Gua.Playtest.Cli/QaSubmission.cs) では、この場合も本文とポリシーが元の依頼に一致することを確認します。

## 検証記録

### 公開版 1.0.1 と Playtest の再送

2026-12-27、Windows x64、.NET SDK 10.0.401 で確認しました。[公開時の verify-reporting](https://github.com/gua-project/gua-qa/actions/runs/49210009763/job/151409520761) に加え、以下は公開後の再検証結果です。

| 対象 | 結果 |
| --- | --- |
| NuGet.org | Gua.Reporting 単独と Gua.Reporting.Cloud からの推移依存を別の新規アプリで復元。3パッケージとも 1.0.1、配布元のコミットは [d6b9f7f](https://github.com/gua-project/gua-qa/commit/d6b9f7f0288df26545bb27bb0a37295c6f94e0bd) |
| 4文書 | 保存済みの Playtest サンプル2件をコピーし、同じ長さの改変、サイズ・SHA-256 の不一致、別 Run の参照、ルート外、欠落、重複、種別の入れ替えを各 Run で拒否。4種類の転送状態を保存しても `result.json` と確定後の `envelope.json` は不変 |
| 公開版の RunOutbox | [Cloud 3e36ded](https://github.com/gua-project/gua-cloud/commit/3e36dedb356163be0b906a0626b8803d2e7a5f36) の一時 Worker と D1 に接続。各 Run で受理後に 201 応答を切断し、別プロセスで同じ ID と同一の 772 バイトを再送。200 で復旧し、登録は各1件。登録先変更、同意撤回、ポリシー変更、キュー改変、受理済み記録の復旧では通信なし |
| 利用側 | [Playtest 29b2d8a](https://github.com/gua-project/gua-playtest/commit/29b2d8a3116c82f4bd85d38af100ccca01ace9a7) の `CloudOutboxTests`、`HeadlessRunnerTests`、`CheckpointReportTests` は計201件成功。旧キューの復元と重複取り込み、別の本文や許可への差し替え、旧形式の閲覧を含む |

上の独立アプリはオフラインで同意撤回までを確認します。応答喪失と再送は別の結合試験で、テスト用クライアントにループバック専用の証明書を指定しました。本番 Cloud と実ユーザーの資格情報は使用していません。

### 初回のパッケージ検証

Windows、.NET SDK 10.0.401、候補版 1.1.0 のローカルフィードで、空のキャッシュから Reporting.Cloud の直接参照と推移依存2件を復元し、実行例と CLI インストール試験が成功しました。Playtest ba00990 のクリックと候補試行の保存データ各1件をコピーし、両方で4参照の保存、転送失敗後の result.json のハッシュ一致、primary.json の1バイト改変の拒否を確認しました。公開版 1.0.1 は [verify-reporting](https://github.com/gua-project/gua-qa/actions/runs/49210009763/job/151409520761) に成功しました。Windows で `./scripts/Test-ReportingPackages.ps1 -Version 1.0.1` を使い、NuGet.org から新規プロジェクトに復元し、4文書の保存とキューの再読込を再確認しました。

初期の #16・#57 の検証では、Windows と .NET SDK 10.0.401 で Release テストが157件成功し、失敗は0件でした。Unity・Godot のエクスポートとローカル Worker の Job 試験はスキップしました。ローカルパッケージ 1.1.0-local.17 の新規プロジェクトでの復元・実行、合成 VFR 動画の往復、[Cloud 2d990d66](https://github.com/gua-project/gua-cloud/tree/2d990d66d3d119a12ae1a90da60939c849e99c2e) の受信スキーマ・MP4 検証関数による照合に成功しました。HTTP と R2 は模擬実装です。

### #57・#62 の再検証

Windows、.NET SDK 10.0.401 で Release 166件成功、失敗0件、Unity・Godot エクスポートとローカル Worker の3件はスキップしました。NuGet.org 1.0.1 とローカル 1.1.0-local.62 を別々の空キャッシュから復元して実行し、両 Reporting パッケージの SDK Package Validation（基準 1.0.1）とローカル CLI インストール試験に成功しました。公開版の実行例は4文書とキューを、開発版はさらに初期成立の履歴を検証します。

### #16 の実 Scenario 往復試験

[Windows での検証結果と再現コマンド](playtest-cloud.md#検証記録) に、録画あり・なしの実行、Cloud 受信側のローカル Worker と D1・R2、ブラウザーでの指定フレーム・操作・状態の照合を記載しています。NuGet.org の 1.0.1 とローカルパッケージ 1.1.0-local.16 の両方で空キャッシュからの復元と実行を確認しました。

### 未確認の結合条件

- 実運用環境での保持期限、モバイル端末での録画・時刻同期、本番 Cloud の閲覧権限は別途確認が必要です。
- [QA #65 のローカル解析](local-analysis.md)は、保存済み Run では `ReadPlaytestSnapshotAsync`、QA の envelope 作成前の録画引き渡しでは `ReadPreparedPlaytestAsync` を使います。後者はローカル閲覧専用です。通常の Run と録画のキューには解析結果を追加しません。外部 AI の実費実行と [Cloud #97](https://github.com/gua-project/gua-cloud/issues/97) の本番配備後の確認は別途必要です。
