# Playtest から Reporting を使う

[Playtest #92](https://github.com/gua-project/gua-playtest/issues/92) ／ [QA #57](https://github.com/gua-project/gua-qa/issues/57) ／ [マニフェスト仕様の実装](https://github.com/gua-project/gua-playtest/pull/98)

## バージョンと復元

QA 1.0.0 は Reporting を単独配布していません。[1.0.1](https://github.com/gua-project/gua-qa/releases/tag/gua-qa-v1.0.1) から4文書の保存と Run キューが利用できます。録画と Checkpoint の追加 API はこのソースからビルドしてください。[公開順](../scripts/phase1-packages.txt) は Gua.Cloud.Client、Gua.Reporting、Gua.Reporting.Cloud の順です。各版はタグ gua-qa-vX.Y.Z に従います。

.NET 10 SDK があれば、次の手順で試せます。ローカル保存だけなら Gua.Reporting を指定します。

~~~sh
dotnet new console -n ReportingDemo -f net10.0
cd ReportingDemo
dotnet add package Gua.Reporting.Cloud --version "[1.0.1]"
~~~

[実行例](https://github.com/gua-project/gua-qa/blob/gua-qa-v1.0.1/tests/Reporting.Consumer.cs) を Program.cs として保存し、`dotnet run` で実行します。架空の4文書を作成し、保存とキュー再読込まで確認します。ネットワークに Run を送りません。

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

- SavePlaytestAsync は run、primary、completion、result の各 playtest-* 種別と対応する .json ファイルを照合します。参照の Run ID、相対パス、バイト数、SHA-256 を確認し、envelope.json を一度だけ作ります。元の result.json を保持し、転送状態だけを transfer.json に更新します。各文書の内容と判定の整合性は Playtest が検証します。
- summary は同じ runId を持つ検証済み v1 の JsonElement です。policyKey は同意時のポリシーを識別する秘密を含まない値にします。認証情報を含めないでください。確定後の再登録は拒否されます。添付の承認と転送は ArtifactOutbox で別に行い、Run の送信からは起動しません。
- AuthorizeAsync は保存済み本文、保存時の policyKey、CancellationToken を受け取り、Task<IAsyncDisposable?> を返します。毎回ポリシーファイルを読み直し、同意、登録先、ポリシーの一致、本文と対象 Run を検証します。許可時は読み取り用に開いたストリーム等を返します。キューは通信終了まで保持してから破棄します。拒否時は呼び出し側でストリームを閉じて null を返すと、通信前に UnauthorizedAccessException になります。
- 再起動後は同じディレクトリを指定し、`queue.PendingSummaryIds(client.RegistrationKey)` の各 ID で SendSummaryAsync を呼びます。再試行の間隔は呼び出し側で管理します。応答喪失時は同じ ID と本文を再送するため、受信側も Run ID で重複を処理する必要があります。送信済み記録は削除しません。[再送と同意撤回のテスト](../tests/Gua.Cloud.Client.Tests/QaRunOutboxTests.cs) を参照してください。

## 動画・操作履歴・Game State を保存する

[QA #16](https://github.com/gua-project/gua-qa/issues/16) の追加 API は、このソースからビルドしたパッケージで利用できます。録画や公開可能な項目の選別は [Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) の担当です。[受け渡し仕様と往復試験](review-contract.md)に、マニフェストの形式と実行例があります。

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

サマリーを共有する場合は、上の `PrepareSummary` の代わりに `await queue.PreparePlaytestSummaryAsync(summary, client.RegistrationKey, policyKey, token)` を使います。呼び出し元が検証した v1 サマリーの Run、Scenario、版、ビルドと環境を追加成果物と照合し、本文を固定します。CLI は 4 文書のマニフェストを使う場合に `report` を `null` とします。`SendSummaryAsync` は添付を転送しません。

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

[QA #62](https://github.com/gua-project/gua-qa/issues/62) の公開 API では、Playtest が共有を許可した [PlaytestProgressV1](https://github.com/gua-project/gua-cloud/blob/2d990d66d3d119a12ae1a90da60939c849e99c2e/cloud/playtest-contract.ts) を v1 サマリーの `playtestProgress` に設定します。[宝箱 A/B/C の例](../tests/Gua.Cloud.Client.Tests/treasure-run.json) と[再送試験](../tests/Gua.Cloud.Client.Tests/PlaytestProgressTests.cs)を参照してください。QA CLI のアダプター出力から自動では取り込みません。

- ローカルでは4文書に元の判定と履歴を残します。共有用データだけを `await report.ValidatePlaytestProgressAsync(progress, token)` で照合できます。この呼び出しは送信しません。
- 共有時は Run ごとに許可された到達点を選び、定義順を維持します。表示名・説明は許可された項目だけに付けます。AI 利用や録画の許可を共有許可に流用せず、機密確認後にだけ `approvedForSharing` と `reviewedForSecrets` を true にします。条件式や objective、生の状態は含めません。
- `PreparePlaytestSummaryAsync` で検証と保存を行い、上記の `SendSummaryAsync` で再送のたびに本文全体の同意を確認します。動画なしでも利用できます。未対応の Cloud が拒否した場合も本文を削らず、同じキューを保持します。
- 動画を共有する場合は、承認済みサマリーの各到達回が索引にも入ります。添付の承認時にこの対応も確認します。索引には機械 ID、runUs、任意の syncKey を使い、表示名を入れません。

## 切り替え

QA CLI は従来の run-outbox とロック、送信済み記録を引き継ぎます。旧版と新版を同時に起動しないでください。Playtest の旧キューは次の手順で扱います。

1. 旧 Playtest の新規実行と常駐送信を止め、登録ごとに同意と設定を確認します。
2. 同意が有効な場合、旧版で `cloud-flush --config <設定ファイル>` を実行します。CloudOutboxFlushed と対象ディレクトリ内の .pending がゼロであることを確認します。無効化や同意撤回時は送信せず、残件を旧版で保管します。残件がある登録の移行は保留します。
3. 切り替え後は新規 Run だけを summary-outbox に登録します。旧ファイルのコピーや過去 Run の再登録は行いません。

## 検証記録

Windows、.NET SDK 10.0.401、候補版 1.1.0 のローカルフィードで、空のキャッシュから Reporting.Cloud の直接参照と推移依存2件を復元し、実行例と CLI インストール試験が成功しました。Playtest ba00990 のクリックと候補試行の保存データ各1件をコピーし、両方で4参照の保存、転送失敗後の result.json のハッシュ一致、primary.json の1バイト改変の拒否を確認しました。公開版 1.0.1 は [verify-reporting](https://github.com/gua-project/gua-qa/actions/runs/49210009763/job/151409520761) に成功しました。Windows で `./scripts/Test-ReportingPackages.ps1 -Version 1.0.1` を使い、NuGet.org から新規プロジェクトに復元し、4文書の保存とキューの再読込を再確認しました。

今回の #16・#57 の検証では、Windows と .NET SDK 10.0.401 で Release テストが157件成功し、失敗は0件でした。Unity・Godot のエクスポートとローカル Worker の Job 試験はスキップしました。ローカルパッケージ 1.1.0-local.17 の新規プロジェクトでの復元・実行、合成 VFR 動画の往復、[Cloud 2d990d66](https://github.com/gua-project/gua-cloud/tree/2d990d66d3d119a12ae1a90da60939c849e99c2e) の受信スキーマ・MP4 検証関数による照合に成功しました。HTTP と R2 は模擬実装です。実 Scenario と本番 Cloud での再生確認は未実施です。
