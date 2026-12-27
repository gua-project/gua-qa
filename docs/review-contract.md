# 部品画像と Playtest 関連成果物の受け渡し

[QA #60](https://github.com/gua-project/gua-qa/issues/60) の部品画像と [QA #16](https://github.com/gua-project/gua-qa/issues/16) の Playtest の送信仕様です。部品画像は対応する Cloud Worker とローカルで結合試験できます。Playtest は [Cloud の録画契約](https://github.com/gua-project/gua-cloud/blob/2d990d66d3d119a12ae1a90da60939c849e99c2e/docs/reviews.md) に従います。

## 部品画像

[設定例](cli.ja.md#ボタンとメニューを同じ-run-で比較する) ／ [アダプター](../examples/SettingsVisual/ComponentCapture.cs) ／ [Cloud #86](https://github.com/gua-project/gua-cloud/issues/86)

1. `GUA_QA_VISUAL_PLAN` で対象を指定した項目に限り `target`、`frameWidth`、`frameHeight` と任意の `viewport` が加わります。対象の特定・状態判定・描画待ち・切り出し・画素比較はテスト側で行います。
2. サンプルは Gua 1.5 系の Godot ブリッジで `GetUiTreeJson()` の `bounds` を参照します。型付きノードだけでは矩形を取得できません。画面遷移完了後、同一セッションで 3 回、同じ ID・状態・矩形を確認し、間に取得した 2 枚の新しいフレームで切り出し画像が一致するまで待ちます。矩形の外で動く背景は判定に影響しません。矩形内に重なった UI や透過部分に見える背景は写ります。UI ツリーと画像の同時取得や、重なりを除く部品の単独描画には Gua 側の追加 API が必要です。
3. UI の論理矩形を `viewport` の横・縦の倍率で変換し、左上は切り下げ、右下は切り上げて描画領域のオフセットを加えます。省略時は等倍・原点です。`crop` は撮影画像の左上を基準にした物理ピクセルで、右端・下端は含みません。範囲外を切り詰めたり、失敗時に全画面を保存したりしません。
4. `visual/check-<id>/target.json` を `kind: "comparison"` で `artifacts.json` に登録します。4 KiB 以内で、成功例は次のとおりです。`comparison.json` と画像は既存の Visual 形式を使います。

~~~json
{
  "id": "confirm", "state": "disabled", "frameWidth": 640, "frameHeight": 360,
  "crop": { "x": 320, "y": 160, "width": 160, "height": 40 }
}
~~~

対象の取得に失敗したら `crop` を省いて `failure` を記録し、同じ場所に `capture_failed.txt` を登録します。`target_missing`（対象なし）、`target_ambiguous`（複数）、`target_hidden`（非表示）、`target_out_of_bounds`（矩形不正）、`target_state_mismatch`（状態違い）、`target_size_mismatch`（寸法違い）、`target_unstable`（安定しない）を区別します。失敗した部品に画像は付けません。以降は `not_run` になります。

QA は計画と出力の ID・状態・寸法・切り出し範囲、比較結果、PNG の寸法と基準画像のハッシュを照合します。部品を含む Run では `envelope.json` のチェックポイントに `images.actual`、取得できた `images.expected`、`images.diff` が入ります。基準はチェックポイント ID、部品 ID、状態、全画面寸法から生成する `baselineName` と環境、切り出し寸法、ブランチで識別します。受信側では `baselineName` をそのまま使用します。

### Run v2 の追加情報

先に Cloud の Worker と会員画面を更新します。`GET /api/openapi.json` の `components.schemas.QaRunV2.properties.visualCheckpoints.items.properties.component.anyOf` に `target`、`frameWidth`、`frameHeight`、`environment`、`baselineName` を持つ形式が含まれることを確認します。`targetId`、`state`、`crop` だけの旧形式しか受け取れない場合は `output: "local"` を使ってください。送信キューで確定した本文は再送時も同一です。

以下は `visualCheckpoints[]` の 1 要素です。全画面の項目では `component` が省略されます。ローカルファイル参照、失敗メッセージ本文、画像本体は送りません。

~~~json
{
  "id": "confirm", "status": "failed", "reason": "baseline_missing", "differentPixels": 0,
  "component": {
    "target": { "id": "confirm", "state": "disabled", "width": 160, "height": 40 },
    "frameWidth": 640, "frameHeight": 360, "environment": "windows-gl",
    "baselineName": "component-287d14fa2546a879e949fe1dccd0f82b04220d4f3b7e25e870d05d4b44da53cd",
    "crop": { "x": 320, "y": 160, "width": 160, "height": 40 }
  }
}
~~~

[Godot サンプルの準備](cli.ja.md#1回のゲーム起動で複数の画面を比較する)後に、次のコマンドで実際の送信予定本文 `visual-run.json` と文字がはみ出した決定ボタンの `actual.png`、`expected.png`、`diff.png` をローカルに書き出せます。出力先には未作成のディレクトリを指定します。

~~~sh
python scripts/test-settings-visual.py --godot <Godot本体> --addon <addons/gua> --components --export ./artifacts/visual-example
~~~

QA と Cloud の作業ディレクトリが隣り合う場合、QA の Release ビルドと Cloud の `bun install` 後に、QA で次のコマンドを実行できます。第 2 引数は OpenSSL 実行ファイルです。ローカルの一時 Worker に合成画像を使った Run を登録し、最初の応答を失った後の再送、部品の 3 枚の関連付け、全画面が共有されていないことを検証します。最後に部品の承認記録を CLI で取り込み、Cloud 設定を外して再実行し、全画面には差分が残り部品だけが一致することを確認します。

~~~sh
node scripts/test-local-worker.mjs ../gua-cloud openssl --v2-visual --components
~~~

明示的に確認した PNG（最大 8 MiB）を同一登録先の送信済み Run に紐付けます。部品画像は `--checkpoint`、`--role` と確認したハッシュを指定して共有します。送信直前にファイルのハッシュと寸法を再検証します。以下のパスは `/api/v1/projects/{project}/runner/` からの相対パスです。

~~~http
PUT runs/{runId}/visual-checkpoints/{checkpoint}/images/{role}
Content-Type: application/json

{"artifact":"6a6102a6-689d-45c8-b314-dac5b17c845c","reviewedForSecrets":true}
~~~

`role` は `actual`、`expected`、`diff` です。`expected` の SHA-256 は比較時の `baselineSha256` と一致させます。受信側は対象 Run とチェックポイント、成果物 ID・版、用途、寸法を確認します。位置コメントは切り出し画像の左上を原点とする 0〜1 の正規化座標を使います。表示の余白は含めません。上例で点 `(0.25, 0.5)` の元画面座標は `(320 + 0.25 × 160, 160 + 0.5 × 40) = (360, 180)` です。過去の基準画像の撮影位置は現在の画像から推定しません。コメントや対応完了の操作で基準やテスト合否を変更しません。

## Playtest の追加成果物

[Reporting API と許可](reporting.md) ／ [データ型と照合](../src/Gua.Reporting/PlaytestEvidence.cs) ／ [Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) ／ [Cloud #87](https://github.com/gua-project/gua-cloud/issues/87)

[保存済み Run の CLI 手順と実 Scenario の往復試験](playtest-cloud.md)では、Playtest の承認済み出力を QA に取り込み、Cloud のローカル Worker とブラウザー上のプレイヤーで照合します。

`artifacts.json` は従来の `playtest-run`、`playtest-primary`、`playtest-completion`、`playtest-result` に次の項目を各 1 件まで追加できます。全参照の `runId`、ルート内の相対 `path`、`bytes`、`sha256` を照合します。追加分はそれぞれ異なる非空の `artifactId`（UUID）を持ちます。元の 4 文書を添付には含めません。

| ローカルの kind | 予約時の kind | 本文と制限 |
| --- | --- | --- |
| `playtest-video` | `video` | MP4。転送は 64 MiB 以内。索引と一組 |
| `playtest-timeline` | `timeline` | 表示順と観測時刻。JSON 16 MiB 以内 |
| `playtest-actions` | 索引内の action / event | 公開用の操作とイベント。JSON 16 MiB 以内 |
| `playtest-states` | 索引内の state | 公開用の状態。JSON 16 MiB 以内 |

- 4 文書内の `runId` を確認します。追加成果物がある場合、`run.json.identity` の `scenarioId`、`definitionVersion`、`scenarioSha256`、`buildId`、`environmentSha256` に、`runId` と Runner が検証した `buildSha256` を加えたものを共通の `identity` とします。v1 サマリーには既存の 6 項目を使います。ハッシュは小文字 64 桁です。
- 追加 JSON は `schemaVersion: 1`、自分の `artifactId`、`identity` を持ちます。索引は `video` に動画の `{artifactId, bytes, sha256}` を、録画を伴う履歴は `timeline` に索引の同じ 3 項目を持ちます。録画がない場合は履歴をローカルに保存し、許可された Checkpoint はサマリーで共有できます。
- 索引には `width`、`height`、正の `timeBaseNumerator` と `timeBaseDenominator`、`frames` を記録します。`number` は 0 から連続する表示順、`pts` は単調増加の非負整数です。表示秒数は `pts × timeBaseNumerator / timeBaseDenominator` です。`runUs` は Run 開始からの単調時計の観測値（µs）で、不明なら明示的に `null` とします。直前に欠落があれば `gapBefore: true` を使います。FPS やゲームの tick から推定しません。
- 各履歴の `entries` は `runUs` 順で `id` は履歴内で一意です。操作には `kind`（`action` または `event`）と `name`、状態には `values`（1〜128 項目の真偽値、数値、識別子）を使います。識別子は `[A-Za-z0-9][A-Za-z0-9._-]{0,127}`、数値の絶対値は 2⁵³−1 以内です。未知のフィールド、自由文や入れ子の状態は認めません。識別子にも個人情報が混入し得るため、公開項目の選別と送信前の内容確認が必要です。

### 承認と関連付け

1. Runner は動画ハッシュの申告が許可された場合に限り、v1 サマリーの recording に status=pending と videoSha256 を設定します。端末に Cloud 資格情報を渡しません。
2. 承認済みの video、timeline の順に `POST artifacts` で runId、kind、bytes、sha256、reviewedForSecrets=true、approvedForSharing=true を予約します。reserved は PUT して complete、writing は complete、ready は既存 ID を使います。
3. 索引は動画の受領 ID、SHA-256、サイズを含む PlaytestTimelineV1 です。PTS は時間単位から µs に丸め、runUs の欠測は null を維持します。許可済みの操作・イベント・状態と共有済み Checkpoint を時刻順に統合します。上限は 2 MiB、36,000 フレーム、8,192 観測です。両方の受領情報と確認済みフラグを `PUT runs/{runId}/recording` に送信します。
4. 受信側で登録先・権限、Run、Scenario 版、ビルド、全成果物の内容・参照を再照合します。関連付けは一括で確定し、初回 201、同じ内容の再送 200 を返します。別 Run の混入、別版への差し替え、未完了、破損、期限切れを拒否します。QA は各送信直前と関連付け前に同意を再確認し、完了済み ID を再利用します。失敗や同意撤回で主結果を変更しません。

### 模擬受信を再現する

.NET 10 SDK と Python、`libx264` を含む FFmpeg、ffprobe が必要です。出力先は未作成のディレクトリを指定します。Cloud には接続しません。

~~~sh
dotnet build Gua.QA.slnx -c Release
python scripts/test-playtest-evidence.py --export ./artifacts/review-example
# Cloud 側で bun install 済みの場合、受信スキーマと MP4 の時刻検証も実行できます。
bun scripts/check-recording-contract.ts ../gua-cloud ./artifacts/review-example
~~~

`summary.json`、`association.json`、`timeline.json`、送信前後の `numbered.mp4` と `received.mp4` を生成します。[試験](../scripts/test-playtest-evidence.py)は可変フレームレートの番号入り動画をデコードし、画像、サイズ、ハッシュ、時間単位 1/1000、PTS 0・40・120・160 を照合します。フレーム 1 の `runUs` は 40500、`open-menu` は −1400 µs、`menuOpen` は +500 µs です。フレーム 2 の観測時刻は不明で、関連操作・状態は推定しません。通常のライブラリは MP4 のコンテナを確認し、動画をデコードしません。

### 結合確認

- [Cloud #86](https://github.com/gua-project/gua-cloud/issues/86) で表示倍率・余白を変えて部品画像とコメント位置を復元し、承認操作や結果への影響がないことを確認します。
- [Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) で実行した Godot の録画で、[Cloud #87](https://github.com/gua-project/gua-cloud/issues/87) の指定フレーム、操作・Game State、到達点を照合しました。[試験コード](../scripts/check-playtest-review.mjs) はダウンロードした映像と索引、未認証の拒否、プレイヤーの描画と時刻差を検証します。本番での保持期限の確認は別途必要です。
- [Cloud #89](https://github.com/gua-project/gua-cloud/issues/89) の再実行・比較では、別ビルドの Run を維持し、同じフレーム番号だけで対応を決めないようにします。
