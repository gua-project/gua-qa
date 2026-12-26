# 保存済み Run の画像・録画を自分の API キーで解析する

[QA #65](https://github.com/gua-project/gua-qa/issues/65) の開発版機能です。ゲームを再起動せず、UI・Visual のスクリーンショットや Playtest の MP4 を確認できます。Gua Cloud の契約は不要です。素材の検証・区間選択・フレーム抽出・履歴の対応付け・結果保存は端末内で行い、説明の生成には OpenAI API を使います。AI の観測と推測は、テストの合否や人間のレビューと分けて扱います。

## まず送信内容を見積もる

`gua-qa analyze --run <id> [--compare <id>]` の最初の ID が調査対象、`--compare` が比較元です。次の例はネットワークも API キーも使いません。開発中は `dotnet build Gua.QA.slnx -c Release` の後、`gua-qa` を `dotnet src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll` に置き換えて試せます。

```sh
gua-qa analyze --config ./gua-qa.json --run run-a
gua-qa analyze --config ./gua-qa.json --run run-a --compare run-b --fps 2 --audio --estimate
gua-qa analyze --state-directory ./state --run run-a --events input,checkpoint,state --before-seconds 5 --after-seconds 60
```

- `--config` ではプロファイルと同じ `stateDirectory`、`--state-directory` では指定した保存先を読みます。両方省略すると `run --ui-project` と同じ `./artifacts/gua-qa` です。Run はその下の `runs/<id>/` に置きます。
- `plan.target` と `plan.baseline` の Run、ビルド、コミット、素材ハッシュを確認します。`selected` は選択区間、`excluded` は対象外、`gaps` は録画欠損です。`warnings` には欠損や時刻不明の理由を記録します。`target.unanalyzed` と `baseline.unanalyzed` は未解析の全区間を示すため、見積もり時は全編が未解析です。画像は `media` のゼロ始まりの番号で示します。
- `plan.estimate` にはリクエスト数、両側を比較する回数、送信画像数、音声秒数、概算米ドル額が入ります。元の映像、音声、文字、チャット、個人情報、鍵や通知の映り込みを自分で確認してください。画面や音声の自動マスキングは行いません。
- `--estimate` は省略可能です。`--allow-external-ai` と同時には指定できません。見積もりのために解析結果や転送キューを作ることはありません。

## 入力と範囲の選び方

| 入力 | 読み込みと比較の条件 |
| --- | --- |
| UI・Visual | `envelope.json` の `image` で、サイズ・SHA-256 が一致するメタデータなしの PNG。1枚8 MiB、各 Run 512枚まで。部品は記録した切り抜き寸法と役割を照合します。UI の TRX だけでは画像説明を生成できません。 |
| Playtest | [Reporting の4文書、動画、時刻索引](reporting.md)を照合します。録画のない Run や入力の Recording から映像を復元することはありません。 |
| Playtest から QA への引き渡し | 共有を予定する場合は [`gua-qa playtest import`](playtest-cloud.md) で先に保存します。進捗も取り込んだ場合は保存時の SHA-256 と照合します。ローカル解析だけなら [Playtest #99](https://github.com/gua-project/gua-playtest/issues/99) の QA 用出力一式を `runs/<id>/` に置いて `artifacts.json` と全参照を検証できます。この場合の `localHandoffOnly` はローカル専用です。 |
| UI・Visual の動画 | `video` の MP4 が1本あれば `--media video` でローカル解析できます。Run 時計の索引がないため、イベント指定と Cloud への映像解析共有には使えません。 |
| 画像と動画が共存 | 既定は画像です。`--media images` または `--media video` で明示できます。選ばなかった種類は警告に残します。 |

動画には信頼できる `ffprobe` と `ffmpeg` の入ったディレクトリを PATH に設定します。ローカルの上限は動画2 GiB、録画時間24時間、展開前の索引と各履歴16 MiB、プローブ結果32 MiB です。実際に扱える長さはフレーム数にも依存します。検証した一時コピーから映像を JPEG に抽出し、縦横とも最大960画素に収めます。MP4 のファイル名やメタデータを API に渡しません。

### 全編とイベント周辺

既定は **全編、毎秒1枚、音声なし** です。入力のない時間も対象です。`--fps 1` から `--fps 10` で密度を変更できます。各時間枠の先頭にある実フレームと、各処理区間の最終フレームを使います。短い点滅は抽出間隔の間に起こると見逃す可能性があります。`completed` も全フレームの目視確認を保証しません。

`--events` を付けた場合だけ、以下の種類をカンマ区切りで選択します。

| 種類 | 対応する観測 |
| --- | --- |
| `input` | `playtest-actions` の `action` |
| `event` | 同じ履歴の `event` |
| `state` | 公開可能な Game State の値やキーが直前の観測から変化した時点。初回・同値も参照用の `snapshot` として残します。 |
| `checkpoint` | 選別した Checkpoint の ID と1始まりの到達回。省略された履歴は推定しません。 |

Checkpoint には、Playtest が選別した `PlaytestProgressV1` を任意で `runs/<id>/playtest-progress.json` に保存します。投影そのもの、または CLI の `playtestProgress`、`details.playtestProgress` を読めます。別 Run・Scenario・定義版・ハッシュの混在は拒否します。入力・状態・到達回の参照は端末内で対応付け、名前、値、目標、履歴を AI に送りません。

イベントごとの窓は前5秒・後60秒です。`--before-seconds` と `--after-seconds` はそれぞれ0〜86400の整数です。両方0にはできません。範囲は先頭の表示時刻からのマイクロ秒で `[startUs, endUs)` として記録します。後0秒のときはイベントのフレームを含めるため終端を1マイクロ秒進めます。両端を録画内に収め、重複・隣接する窓を結合し、`gapBefore` の直前フレームから次の実測時刻までを除きます。時刻が一致するか、連続した実測値で挟める場合だけイベントを表示中のフレームに対応付けます。欠測をまたぐ補間や、対象なしの場合の全編送信は行いません。

`--audio` で音声の利用を許可すると、各区間の先頭の音声トラックをモノラル16 kHzの PCM に変換します。音声なしは `absent`、音声利用の指定なしは `disabled`、索引が音声なしと申告していた場合は `withheld` です。使用した区間は `used`、長さ不足や抽出失敗は `incomplete`、`failed` として映像だけで続行します。

### 2 Run を比較する

同じ種類の別 Run を明示します。Playtest は Scenario ID、定義版、Scenario ハッシュの一致が必要です。実際の表示時刻をそれぞれ録画開始からの経過時間に変換し、重なる区間で比較します。進行速度をそろえる補正はしません。長い側の終盤など片側だけの区間では、存在する側の観測だけを残して `difference` を空にします。比較元が見つからないときや共通区間がないときは課金実行を開始しません。

画像は Checkpoint ID と役割、従来の単画面 Visual では役割、その他は Run 内の相対パスで対応付けます。差分のない Run に存在しない `expected.png` や `diff.png` は `excludedImages` に記録します。実画像の対応が取れない場合は比較を止めます。

## 選択した素材を OpenAI に送る

**`--allow-external-ai` は今回の実行の送信と利用者負担の API 料金を承認する指定です。** 請求先は利用者の OpenAI API アカウントです。録画への同意、プレイ中の Planner の利用許可、QA の通常の `output: "cloud"` 設定はいずれも解析の許可にはなりません。

PowerShell 7 の例です。鍵は引数、設定ファイル、ソース管理、履歴に書かず、信頼できるローカル環境から渡します。

```powershell
$env:GUA_QA_OPENAI_API_KEY = Read-Host "OpenAI API key" -MaskInput
try {
    gua-qa analyze --config ./gua-qa.json --run run-a --fps 2 --audio --allow-external-ai
} finally {
    Remove-Item Env:GUA_QA_OPENAI_API_KEY -ErrorAction SilentlyContinue
}
```

起動した QA は専用環境変数を子プロセスの起動前に取り除きます。鍵は OpenAI への HTTPS 認証にだけ使います。リダイレクトには従いません。送信するのは固定の指示、形式、匿名の対象・比較元ラベル、時刻と選択したメディアです。Responses API は `store: false` を指定します。Run ID、ビルド情報、ファイルパス、Game State の値、プロバイダーの生のエラー本文は解析用の送信内容に含めません。

| 処理 | モデルと推論設定 | 見積もりの入力・出力単価（100万トークンあたり、米ドル） |
| --- | --- | --- |
| 画像説明 | [GPT-6.1 Terra](https://developers.openai.com/api/docs/models/gpt-6.1-terra) / low | 1・5 |
| 動画・音声、2 Run の比較 | [GPT-6.3 Astra](https://developers.openai.com/api/docs/models/gpt-6.3-astra) / low | 8・40 |

概算には画像あたり入力1,024、リクエストあたり追加入力1,500と出力1,024、音声は[料金表](https://developers.openai.com/api/docs/pricing)の1秒あたり入力20を使います。画像は1組ずつ、録画は最長 `30 ÷ fps` 秒ずつ処理します。実際の画像サイズ、回答の長さ、推論、料金改定などで請求額は変わります。概算は上限ではありません。1回答の出力上限は4,096トークンです。

### ローカル実行直後に処理する

後処理は既定で無効です。`--analyze` 以降に解析オプションを置きます。次の1行目は見積もりだけです。2行目はローカルに鍵があり、送信と費用を承認した場合の指定です。

```sh
gua-qa run --config ./gua-qa.json --profile desktop --analyze
gua-qa run --config ./gua-qa.json --profile desktop --analyze --compare run-b --allow-external-ai
```

`run --ui-project <path> --analyze` でも指定できます。ゲームと端末の解放後に処理し、テスト失敗時も保存済みの素材があれば確認します。`listen` はこの指定を受け付けず、Cloud ジョブや配布されたプロファイルだけで BYOK 解析を始めることはありません。

## 結果を読む

有料実行を指定すると標準出力に `analysisId`、`resultFile`、`sha256`、状態、場面数、両側の解析範囲と音声利用状況が出ます。`resultFile` は `stateDirectory` からの相対パスです。原本は `analysis/<analysisId>.json` で `schemaVersion: 1` です。`runs/<id>/result.json`、`envelope.json`、`transfer.json`、入力の Recording や Replay を書き換えません。

```powershell
$result = Get-Content -Raw -Encoding utf8 ./state/analysis/<analysisId>.json | ConvertFrom-Json
$result.scenes | Select-Object @{n='開始秒';e={$_.target.range.startUs / 1e6}}, observation, motion, sound, inference, difference
$result.scenes[0].target.references
```

- `plan` はモデル・設定・両端の識別情報・素材・見積もりです。`scenes[]` は観測、動き、音、推測、差分を分離します。各側の `asset` は画像または動画の番号で、`range` は場面の始点と終点、`frames` は実際に渡した表示順番号・PTS・メディア時計・Run 時計、`references` は Action、イベント、状態、Checkpoint 到達回です。片側だけの場面ではもう一方は `null` です。
- `notAnalyzed` は見積もり、`running` は処理中、`completed` は完了です。`partial` ではイベント絞り込み、録画欠損、音声の不足、途中の失敗などにより未解析の箇所があります。`reason` と `unanalyzed`、`unanalyzedImages` を確認します。`cancelled` は Ctrl+C、`failed` は結果が得られなかった状態です。中断時は完了済みの場面を残します。
- 単独コマンドは通常0、引数不正2、解析・共有エラー3、中断4を返します。意図的な絞り込みなどによる `partial / incompleteCoverage` は0です。`run --analyze` は元のテストの終了コードを返します。
- 解析の自動再試行はありません。再解析は新しい解析 ID を発行し、送信すると再度料金が発生します。Cloud への転送だけの再試行には `analyze retry` を使います。

## 確認済みの説明だけを Cloud に送る

この手順は任意です。管理者は先に [Cloud #97](https://github.com/gua-project/gua-cloud/issues/97) の受信側を配備します。D1 の `0032_qa_analyses.sql` までを適用し、対応 Worker を配備します。`GET /api/v1/status` の `schemaVersion` が 32 であることを確認してから QA の送信を有効にします。現在の Team・Studio で `qaAnalysis` が利用でき、同じプロジェクトと Runner に両側の Run と対象素材が共有済みであることが必要です。解析は Cloud の AI 実行枠を使いません。

1. [通常の Run と確認済み画像](cli.ja.md)、または [保存済み Playtest Run と承認した録画・索引](playtest-cloud.md)を先に送ります。Checkpoint 画像は `--checkpoint`・`--role` を使います。解析の送信が素材を自動で追加することはありません。
2. ローカルの `completed` または `partial` の JSON を読み、説明文や推測に秘密・個人情報が含まれないことを確認します。次の例を `runs/` の外、アダプターが書き込めない場所に置きます。ID は実際のものに、`sha256` は CLI が表示した結果ファイルの64桁の小文字ハッシュに、`cloud` は設定の内容に置き換えます。比較の場合は同じ結果ファイル内の両側を確認してください。
3. 送信先、承認、内容を変更した場合は送信を止めます。同意を撤回するには承認ファイルを削除するか許可を false にします。すでに送信した内容の削除は別手続きです。

```json
{
  "schemaVersion": 1,
  "runId": "run-a",
  "analysisId": "33c32394-6c24-4555-a094-ad39ba5d8347",
  "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "cloud": {
    "project": "game",
    "runnerId": "runner-game",
    "origin": "https://cloud.gua-project.dev/"
  },
  "approvedForSharing": true,
  "reviewedForSecrets": true
}
```

```sh
gua-qa analyze send --config ./gua-qa.json --run run-a --analysis 33c32394-6c24-4555-a094-ad39ba5d8347 --approval ./review/analysis.json
gua-qa analyze retry --config ./gua-qa.json --run run-a --analysis 33c32394-6c24-4555-a094-ad39ba5d8347 --approval ./review/analysis.json
```

再送は `analysis-outbox/<analysisId>.json` が作られた通信失敗時だけ必要です。このキューには登録先・承認ファイル・送信本文のハッシュと送信済みフラグを保存します。承認ファイルは空白を含め元のままにし、元の Run・素材・結果を保持してください。鍵は必要ありません。承認を再確認し、専用の `analyses:write` 権限と受信対応を確認した後に、結果の投影を送信します。同じ ID・同じ内容の再送は二重登録されません。

共有するのは両端の Run・ビルド・素材の識別情報、時刻索引のハッシュ、範囲、フレーム番号、音声の利用状況、設定、解析結果の文章です。ローカルの履歴や個々の `references`、API キー、生のプロンプト、メディア、承認ファイル自体は含めません。共有済みの録画・索引との関連はサーバー側の受領記録で照合します。受信は512 KiBまでです。解析結果の送信が失敗しても、ローカルの結果や通常の Run・録画の転送状態は維持されます。

## 開発者向けの検証

Release ビルド後に以下を実行します。FFmpeg、Python、PowerShell 7 を使用します。プロバイダー役はテスト内の HTTP ハンドラーです。実費や実際のモデルによる観測の正しさは別途確認してください。

```sh
dotnet test Gua.QA.slnx -c Release --no-build
python scripts/test-local-analysis.py
python scripts/test-visual-baseline.py
python scripts/test-playtest-evidence.py
python scripts/test-playtest-evidence.py --handoff /path/to/qa-export/<runId>
node scripts/test-local-worker.mjs ../gua-cloud /path/to/openssl --analysis
```

最後の試験には対応する Cloud ソース、インストール済みの Worker 依存関係と OpenSSL が必要です。使い捨てのローカル D1・R2 に画像説明と録画比較を保存し、成功応答を失った後で同じ内容を再送します。本番サービスや実際の API キーは使いません。
