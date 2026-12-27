# 保存済みの Playtest Run を Gua Cloud で確認する

[QA #16](https://github.com/gua-project/gua-qa/issues/16) の開発版向け手順です。Scenario の実行、判定、録画と公開項目の選択は Playtest が担当します。QA は [Reporting の公開 API](reporting.md) で保存・照合し、Runner で承認された範囲だけを転送します。ゲーム、Planner、アダプターを起動せず、端末にも資格情報を渡しません。

| 目的 | QA での操作 | Cloud に届くもの |
| --- | --- | --- |
| ローカル保存・解析 | `playtest import` まで | なし。送信キューも作りません |
| 結果の共有 | `preview` で追加指定なし | 判定、終了コード、Scenario 版、ビルド・環境・端末などの v1 サマリー |
| 到達点の共有 | `--progress` を追加 | Playtest で選んだ Checkpoint。動画なしでも利用できます |
| 映像の確認 | `--recording` を追加 | 動画ハッシュを申告したサマリー、動画と時刻索引。`--actions`、`--states` で公開用の操作・イベントと Game State を個別に含めます |

`preview` 自体は送信しません。`--progress` と `--recording` は併用できます。録画があっても、動画を共有しない設定では動画ハッシュも送りません。通常の送信には外部 AI の利用や解析結果の共有は含まれません。

## 1. Runner に保存先を用意する

.NET 10 でこのリポジトリの `dotnet build Gua.QA.slnx -c Release` を実行します。以下の PowerShell 7 の `gua-qa` は、開発版の CLI または `dotnet ./src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll` を指します。既存の `test.type` が `playtest` のプロファイルを使えます。ローカル用 `gua-qa.json` の例です。

```json
{
  "schemaVersion": 1,
  "productRoot": "C:\\Games",
  "stateDirectory": "C:\\QA\\state",
  "profiles": {
    "choice": {
      "source": {
        "provider": "existing",
        "productPath": "Game.exe",
        "entryPoint": "Game.exe",
        "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
      },
      "test": { "type": "playtest", "executable": "C:\\Tools\\Gua.Playtest.Cli.exe" },
      "deviceId": "aa00b64a-78a8-4b69-af73-742371ce933f",
      "output": "local"
    }
  }
}
```

パス、端末の GUID と実行したビルドの SHA-256 を実値に置き換えます。`existing` の `commitSha` があればそれも使用します。`sha256-…` 形式のビルド ID、実行時に記録された実行ファイル・環境のハッシュ、録画索引、設定の間で不一致があれば停止します。`stateDirectory` には元の4文書を保存します。パス、引数、判定根拠などを含むため、Runner 専用の非公開領域を使ってください。

## 2. Playtest から受け取る

`$cli` は Playtest CLI のパス、`$out` はその出力ルート、`$id` は保存された Run ID とします。`$from` は Run ID と同名のディレクトリです。`--os` に実行端末の `Windows`、`Linux`、`macOS`、`Android`、`iOS`、`Other` のいずれかを指定します。例では Windows を使います。次の3通りから1つを選びます。

### 4文書のみ

```powershell
$from = "$out/artifacts/$id"
gua-qa playtest import --config ./gua-qa.json --profile choice --from $from --os Windows
```

通常の保存先から `run.json`、`primary.json`、`completion.json`、`result.json` だけを読み取ります。元の Run に録画があっても、ディレクトリ内のファイルを探索して添付することはありません。

### 4文書と到達点

共有する ID と内容を確認し、Playtest で許可した到達点だけを書き出します。

```powershell
$from = "$out/artifacts/$id"
& $cli report --run $from --allow-root $out --json --qa-checkpoint count-1 --qa-checkpoint count-2 --approve-sharing $id --reviewed-for-secrets > "$out/progress.json"
gua-qa playtest import --config ./gua-qa.json --profile choice --from $from --os Windows --prepared "$out/progress.json"
```

### 録画を含む場合

[Playtest の録画手順](https://github.com/gua-project/gua-playtest/blob/1d2fc17ee2f86cc6fcf1d5352248e5ccadd2980a/docs/run-video.md) に従い、撮影前に録画許可を得ます。次に QA へ渡すファイルと到達点をプレビューします。到達点が不要なら `--qa-checkpoint` はすべて省きます。

```powershell
$read = @('report', '--run', "$out/artifacts/$id", '--allow-root', $out, '--json')
$selection = @('--qa-checkpoint', 'count-1', '--qa-checkpoint', 'count-2')
$preview = (& $cli @read @selection --qa-video preview | ConvertFrom-Json).details
$preview | ConvertTo-Json -Depth 20
```

映像、音声の有無、4文書、索引、操作・状態、進捗を確認します。QA への引き渡しを許可する場合だけ、空の出力先へ書き出します。

```powershell
$dest = (New-Item -ItemType Directory ./qa-export).FullName
& $cli @read @selection --qa-video $preview.approvalSha256 --approve-sharing $id --reviewed-for-secrets --qa-output-root $dest --allow-root $dest > "$dest/prepared.json"
gua-qa playtest import --config ./gua-qa.json --profile choice --from "$dest/$id" --os Windows --prepared "$dest/prepared.json"
```

`--prepared` には CLI 応答全体を渡します。録画では `PlaytestVideoPrepared` の Run ID、ファイル一覧、`completion.json` の録画記録と選択した進捗に対する承認ハッシュを照合します。進捗単独では `PlaytestProgressPrepared` を使います。元の Run はそのまま残ります。QA は検証後に `stateDirectory/runs/<id>` へ一括で保存し、既存の Run は上書きしません。初期状態は Cloud 設定があっても `LocalOnly` です。

## 3. Cloud へ送る範囲を確認する

[Runner の登録](../README.ja.md#gua-cloud-と連携する) を済ませ、`gua-qa.json` に `cloud` を追加します。例の接続先と ID は自分の登録先に合わせてください。プロファイルの `output` を `"cloud"` に変更します。動画ハッシュの申告と録画共有を許可した場合だけ、同じプロファイルに `"declarePlaytestRecording": true` を設定します。録画契約と進捗に対応した受信側を使用してください。

```json
{
  "cloud": {
    "origin": "https://cloud.gua-project.dev/",
    "project": "your-project",
    "runnerId": "your-runner"
  }
}
```

`--connection` には実行時のゲームへの接続結果を指定します。`ready`、`connection_failed`、`authentication_failed`、`build_mismatch`、`timed_out` のいずれかです。成功した Run には `ready` が必要です。保存済み Run の送信では `trigger` を `manual` とし、`device.id` は設定の GUID をハイフンなしで `device-` に続けます。実行時の OS と接続結果は Runner で確認してください。

```powershell
$review = "C:\QA\review\$id.json"
gua-qa playtest preview --config ./gua-qa.json --run $id --connection ready --progress --recording --actions --states > $review
```

上の例はすべてを選んでいます。サマリーだけを送る場合は `--connection ready` まで、到達点を追加する場合は `--progress` までにします。動画と索引は一組です。一度登録したサマリーに後から録画を追加することはできません。

承認ファイルの親ディレクトリは Runner 管理下に作成し、`stateDirectory/runs` の外に置きます。ゲームやアダプターに書き込みを許可しません。プレビューには送信先、Run ID、保存済みレポートの SHA-256、送信する `summary` 全文、選択した添付の種類・ID・サイズ・SHA-256 が入ります。QA は一般的な鍵の形式を検査しますが、すべての秘密や画面内の個人情報を検出できるわけではありません。添付自体も開いて確認してください。**転送を許可し、秘密・個人情報の確認を終えた場合だけ、最上位の `approvedForSharing` と `reviewedForSecrets` を両方 `true` にして保存します。** 進捗内の同名の項目は Playtest での承認です。

```powershell
gua-qa playtest send --config ./gua-qa.json --run $id --approval $review
# 初回のキュー作成後、通信中断や再起動から復旧するとき
gua-qa playtest retry --config ./gua-qa.json --run $id --approval $review
```

- `send` は選択全体を照合してからサマリー、動画、承認済みの履歴を統合した索引、関連付けの順に処理します。4文書そのもの、生のトレース、目的文、ローカルのパスや資格情報を送りません。`result.json` と Playtest の終了コードを保持し、後処理に失敗した成功 Run では判定 `Passed` と CLI 終了コード 11 を区別します。QA コマンドの終了コードは取り込みや転送の成否を示します。
- `summary-outbox` と `playtest-evidence-outbox` に承認ファイルのハッシュを記録します。`transfer.json` はサマリーの状態だけを表します。再送時は承認ファイルを空白も含めて維持してください。サマリー保存直後に停止した場合は不足している添付キューを作成し、送信済みの受領 ID を再利用します。重複、拒否、容量超過や中断で主結果を変更しません。
- 同意を撤回する場合は承認ファイルを削除するか、設定を `local` に戻します。各送信と関連付けの開始前に設定と承認を再確認します。開始済みの処理、受信済みデータの削除は別途管理します。通常の `runs retry` や `artifacts retry` 経由でこの承認を代用することはできません。
- [ローカル解析と解析結果の共有](local-analysis.md) は任意です。`playtest import` 後の Run に対して `analyze` を実行し、説明・比較を別の成果物として保存します。比較では両 Run の ID、Scenario と版、両側の録画・索引を照合します。[Cloud #97](https://github.com/gua-project/gua-cloud/issues/97) の受信側を先に配備し、対応する Team・Studio の組織で別の承認と `analyses:write` を使います。拒否や中断時もローカルの解析結果と通常の共有は保持されます。

## 4. ローカル Cloud との往復試験

[受信契約と合成 VFR の JSON 例](review-contract.md#模擬受信を再現する) に加え、[実際のプレイヤーでの照合](../scripts/check-playtest-review.mjs)を実行できます。Windows、.NET SDK 10、FFmpeg と ffprobe、Node.js 26、Bun、OpenSSL、Edge を使った例です。別の Chromium 系実行ファイルを使う場合は `GUA_QA_BROWSER` に絶対パスを指定します。

1. [Playtest の live-choice](https://github.com/gua-project/gua-playtest/tree/1d2fc17ee2f86cc6fcf1d5352248e5ccadd2980a/fixtures/live-choice) を `-FirstSide left` と `recording-script.json` で実行します。上の手順で `count-1` と `count-2` の両方を選んだ録画を用意します。録画なしで別の Run を作る場合は、`$out/artifacts/<id>` と同じ出力ルートの `$out/progress.json` を指定します。
2. [Cloud の受信側](https://github.com/gua-project/gua-cloud/tree/a51d00de011c34fef105cb51e6bd6a52d0390228) で `bun install --frozen-lockfile` と `bun run build` を実行します。次のコマンドは QA のルートから起動します。`--playtest-progress`、`--playtest-browser`、`--analysis` は個別に省略できます。
3. **テスト用の公開可能なサンプルだけを渡してください。** 試験では一時的な Wrangler、D1、R2 と登録情報を使い、選択したサンプルの操作・状態を含む承認を試験内で作成します。解析の生成には模擬プロバイダーを使用します。

```powershell
dotnet build Gua.QA.slnx -c Release
dotnet test Gua.QA.slnx -c Release --no-build
node scripts/test-local-worker.mjs ../gua-cloud openssl --playtest ./qa-export/prepared.json --playtest-progress ./no-video/progress.json --playtest-browser --analysis
```

### 検証記録

Windows の .NET SDK 10.0.401 で Godot のエクスポート試験を含む Release テストが 229 件成功し、失敗は 0 件でした。通常実行でスキップした 4 件のうち、Worker を必要とする 3 件は上記の一時環境で成功しました。Unity のエクスポートは未実施です。Cloud 側でも録画・進捗・解析に関する 19 件の試験が成功しました。

[Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) の Windows 録画を Godot 4.7 とスクリプトで実行しました。`live.star` v1 の Run `31e9f6bd494b4ff48b82c8826fb7ae16` は `Passed / GoalSatisfied`、800 × 448、43 フレーム、音声なしでした。Cloud からダウンロードした MP4 の全バイト、索引の SHA-256、全フレームの時刻、操作・状態と到達点が元データに一致しました。チェックポイント `count-1.1` と `count-2.1` はそれぞれ Run 時刻 1,581,374 µs と 3,373,988 µs です。

Edge のレビュー画面でフレームを選び、元動画を FFmpeg でデコードした RGB 値と描画を8ピクセル間隔で比較しました。各色成分の絶対差の平均は 4 未満です。表は表示した操作と直前の対象ボタンの状態です。時刻差はフレームの Run 時刻を基準にしています。実行ごとにフレーム番号・時刻は変わります。

| フレーム | PTS（µs） | Run 時刻（µs） | 操作と差（µs） | Game State と差（µs） |
| ---: | ---: | ---: | --- | --- |
| 10 | 1,257,000 | 1,449,036 | `click.left` +17,748 | `left.visible=true` −289,968 |
| 23 | 2,986,000 | 3,178,160 | `click.left` +83,958 | `left.visible=true` −153,618 |
| 36 | 4,661,000 | 4,853,490 | `click.right` +95,007 | `right.visible=true` −141,270 |

- 4文書だけの Run、動画なしの2到達点、録画の途中終了も確認しました。欠測区間や最後の計測より後の到達にフレームを推測で割り当てません。
- 関連付けの成功応答を 502 に置き換え、同一の動画・索引 ID を再送して復旧しました。未認証の閲覧は 401 でした。通常共有が成功した組織で解析取り込みだけが 403 になり、一時組織を Team に変更して同じ解析を再送できました。比較の試験でも両 Run の素材を照合しました。
- [QA の回帰試験](../tests/Gua.Cloud.Client.Tests/PlaytestHandoffTests.cs)で改変、ルート外参照、別端末、承認撤回、中断、重複や未承認の Game State が混入しないことを確認できます。検証範囲はローカルの Worker までです。本番配備、実費を伴う AI 実行、モバイル端末での撮影は含みません。

関連する実装は [QA #57](https://github.com/gua-project/gua-qa/issues/57) の Reporting、[QA #62](https://github.com/gua-project/gua-qa/issues/62) と [Playtest #114](https://github.com/gua-project/gua-playtest/issues/114)・[#115](https://github.com/gua-project/gua-playtest/issues/115) の進捗、[Cloud #87](https://github.com/gua-project/gua-cloud/issues/87) の録画レビュー、[QA #65](https://github.com/gua-project/gua-qa/issues/65) の解析です。[Playtest #129](https://github.com/gua-project/gua-playtest/pull/129) で4文書の照合とサマリーの再送が公開版 1.0.1 に移行しました。[旧キューの移行手順](reporting.md#切り替え) も参照してください。
