# gua-qa CLI

[English](cli.md) | **日本語** · [README](../README.ja.md)

[ローカル実行](#ローカルだけで試す) · [設定](#プロファイル) · [UI](#guatesting-の-ui-テストを実行する) · [成果物](#承認済みの成果物を-cloud-に送る) · [Visual](#visual-テストの基準画像をローカルで管理する)

`gua-qa` は .NET 10 のツールです。Runner 管理者が用意した `gua-qa.json` からプロファイルを選択し、成果物の取得とビルド、端末の予約、ゲームの起動、テストの実行、結果の保存を行います。[設定スキーマ v1](schemas/gua-qa-v1.schema.json) はツールにも同梱されています。

## cloud-auth register (Windows)

```text
gua-qa cloud-auth register --origin <https-origin> --project <project-id> --name <display-name>
```

Windows の現在のユーザーで Runner の登録を申請します。コマンドを終了せず、組織管理者が Cloud の確認画面と最初の出力の `registrationId` を照合し、10 分以内に承認します。

| 標準出力（1 行ごとの JSON） | 意味 |
| --- | --- |
| `{"registrationId":"…"}` | 承認待ちです。まだ登録は完了していません。 |
| `{"runnerId":"…"}` | 資格情報を Windows 資格情報マネージャーに保存しました。終了コード 0 を確認し、`cloud enable --runner-id` にこの ID を使います。 |

資格情報の平文は表示しません。同じ接続先とプロジェクトで QA または Playtest の資格情報が保存済みなら上書きせずに停止します。失敗時は終了コード 3、タイムアウトやキャンセル時は 4 です。再申請前に Cloud で登録状態を確認してください。

このコマンドは Runner を起動せず、Windows のタスクも作成しません。AI に導入から任せる場合は [Windows Runner の AI 向け実行手順](agents/runner-setup-windows.md) を使用してください。

## ローカルだけで試す

.NET 10 SDK と CLI を用意し、リポジトリ直下で次のコマンドを実行します。設定ファイルや Cloud アカウントの準備は不要です。[CLI の導入手順](../README.ja.md#導入する)

```sh
gua-qa run --ui-project ./examples/Gua.UiTests
```

CLI がプロジェクトをビルドして UI テストを実行し、`result.json` の保存先を表示します。同じディレクトリの `ui.trx` で個々のテスト結果を確認できます。

## プロファイル

### 自分のゲームで設定を作る（開発版）

ビルド済みゲームの実行ファイルを用意し、信頼できる作業ディレクトリで次の2つを実行します。

```sh
gua-qa init
gua-qa run
```

`init` は対話端末でゲームのパス、テストの種類、必要なアダプターやテスト DLL、プロファイル名を尋ねます。Visual では基準画像名を1つ入力すると単画面、`title,settings-open,pause-menu` のように入力すると複数画面の比較を設定できます。基準画像をアダプターで管理する場合は空欄にします。

`init` はゲームの親ディレクトリを `productRoot` に設定し、実行ファイルの SHA-256 を計算して端末 GUID を生成します。既存の端末には `--device-id <GUID>` を指定できます。新しい設定は作業ディレクトリの `gua-qa.json` に、結果は設定ファイルの隣の `artifacts/gua-qa` 以下に保存されます。既存ファイルの初期化と同名プロファイルの追加はできません。

### よく使うコマンド（開発版）

以下は最初に `smoke` でゲームの終了コードを確認し、次に Visual 用の `desktop` を既定にする例です。パス、基準画像名、環境、寸法はゲームとアダプターに合わせてください。

```sh
gua-qa init ./build/Game.exe
gua-qa run
gua-qa profile add desktop visual --adapter ./tools/Visual.exe --baseline title --environment windows-gl --width 1280 --height 720
gua-qa profile default desktop
gua-qa validate
gua-qa run
gua-qa status
```

| 目的 | 短縮形 | 既存の指定方法 |
| --- | --- | --- |
| ゲームを指定して初期化 | `gua-qa init ./Game.exe` | `gua-qa init --game ./Game.exe` |
| プロファイル追加 | `gua-qa profile add desktop visual` | `gua-qa profile add --name desktop --type visual` |
| プロファイルを指定して実行 | `gua-qa run desktop` | `gua-qa run --config ./gua-qa.json --profile desktop` |
| 設定検証 | `gua-qa validate` | `gua-qa validate --config ./gua-qa.json` |
| UI テストプロジェクトを実行 | `gua-qa run ./tests` | `gua-qa run --ui-project ./tests` |
| 接続設定済みの Cloud 出力を有効化 | `gua-qa cloud enable desktop` | `gua-qa cloud enable --profile desktop` |

- `run` は明示した ID、設定の `defaultProfile`、唯一のプロファイルの順で選びます。既定を解除するには `gua-qa profile default --clear` を実行します。候補が複数残れば端末で選択します。CI や入力のリダイレクト時は、曖昧な指定を終了コード 2 で拒否します。
- `run tests` はプロファイル名です。UI テストのディレクトリには `./tests` のようにパスを指定します。`.csproj` ファイルも指定できます。プロジェクトを直接実行するときは設定ファイルを使いません。
- これらの設定操作とプロファイル実行では `--config <ファイル>` を指定できます。自動参照するのは現在のディレクトリだけです。`listen` や成果物の送信には従来どおり設定ファイルを明示します。
- `profile add` はコピー元のソース（固定したハッシュを含む）、端末、ゲーム引数を引き継ぎ、出力をローカルにします。コピー元は `--from smoke` で指定できます。省略時は `run` と同じ選択規則です。
- 最初から Visual を使う場合は `gua-qa init ./Game.exe --name desktop --type visual --adapter ./Visual.exe` に比較条件を追加します。UI は `--type ui --assembly ./tests/Game.Tests.dll` または `--type ui --adapter <実行ファイル>`、Playtest は `--type playtest --adapter <実行ファイル>` を使います。ゲーム引数は初期化時に `--game-arg`、アダプター引数は `--adapter-arg` を必要な回数だけ指定します。

### ビルド更新と状態確認（開発版）

`gua-qa status` は既定のプロファイル、出力先、実行ファイルのハッシュ、必要なファイルの有無、端末予約、直近の完了結果を確認します。`Ready` はローカルでの事前確認を通過した状態です。ゲームは起動せず、Cloud にも接続しません。設定がない場合も `artifacts/gua-qa` の直近の結果を表示します。登録済みの iOS ランタイムへの接続を確認する場合だけ、macOS で `gua-qa status --check-devices` を使います。認証にキーチェーンを使います。

再ビルドでハッシュが変わった場合は、ビルドの出所を確認し、`gua-qa profile refresh` または `gua-qa profile refresh desktop` を実行します。新旧の SHA-256 を確認し、`y` を入力すると選択した `existing` プロファイルのハッシュだけを更新します。同じゲームを使う別のプロファイルや `commitSha` は変更しません。自動化では確認済みの新しい値を `--reviewed-sha256 <SHA-256>` で指定します。`run` はハッシュを自動更新しません。

### 設定ファイルの管理

設定ファイルは Runner 管理者がローカルで管理します。`listen` に渡すファイルは、ゲームのチェックアウト先とは別の、管理者が書き込める場所に置いてください。このファイルで実行ツール、アダプター、許可するルートディレクトリを指定します。秘密情報を記載する必要はありません。

`gua-qa validate --config ./gua-qa.json` は設定の形式と組み合わせを検査します。実ファイル・ハッシュ・資格情報・端末の照合は実行時に行います。`gua-qa schema` でインストール済みバージョンのスキーマを取得できます。

- `schemaVersion` は整数の `1` です。`productRoot` は承認済み成果物ルート、`stateDirectory` は Runner が継続して使用する作業ルートです。どちらも絶対パスを指定します。
- `profiles` のキーが CLI と Cloud で指定するプロファイル ID です。各プロファイルで `source`、`test`、端末を指定します。`timeoutSeconds` はビルドからテスト終了までの制限時間で、既定値は300秒です。
- デスクトップでは `deviceId` に固定 UUID を指定し、`gameArguments` は引数の配列で渡します。iOS は後述の `ios` を使います。

| source.provider | 追加の設定 |
| --- | --- |
| existing | `productPath` と `entryPoint` はどちらも productRoot からの相対パスです。`sha256` は起動ファイルの SHA-256 です。`commitSha` は省略できます。 |
| ci | `archive` は ZIP ファイルの HTTPS URL です。`archiveSha256` は ZIP 全体の SHA-256 です。`entryPoint` は展開先からの相対パスです。`commitSha` は省略できます。 |
| godot | `repository`、`trustedRef`、`commitSha` に加え、Godot の `editor` の絶対パスと `preset` を指定します。 |
| unity | 同じ Git 設定に `editor` の絶対パスと `target`（windows64 または linux64）を指定します。Godot・Unity の `projectDirectory` はチェックアウト先からの相対パスで、既定値はリポジトリのルートです。 |
| custom | 同じ Git 設定にローカルの `registryFile` の絶対パスと `commandId` を指定します。レジストリには次の形式で登録します。 |

独自コマンドの登録例です。ビルドツールは `GUA_BUILD_OUTPUT` が示すディレクトリにゲームを出力します。

```json
{
  "desktop": {
    "executable": "C:\\BuildTools\\package-game.exe",
    "arguments": ["--configuration", "QA Desktop"],
    "entryPoint": "Game.exe"
  }
}
```

Git の `repository` には、ローカルリポジトリの絶対パスまたは GitHub の HTTPS URL を指定します。`trustedRef` には refs/heads/ または refs/tags/ で始まる ref を、`commitSha` には40桁の固定 SHA を指定します。

## テスト種別と出力

`test: { "type": "process" }` は起動したデスクトッププロセスの終了を待ち、終了コードを取得します。`ui`・`visual`・`playtest` で外部アダプターを使う場合は、`test.executable` に実行ファイルの絶対パス、`test.arguments` にテスト定義やオプションを配列で指定します。UI テスト DLL は [`test.assembly` で直接実行](#guatesting-の-ui-テストを実行する)できます。Visual の比較条件は [基準画像とシナリオ](#visual-テストの基準画像をローカルで管理する)を参照してください。

アダプターの作業ディレクトリは Run 専用の `stateDirectory/runs/<runId>/` です。CLI は環境変数 `GUA_QA_RUN_ID`、`GUA_QA_DEVICE_ID`、デスクトップの `GUA_QA_PROCESS_ID`、`GUA_QA_PRODUCT`、`GUA_QA_BUILD_SHA256`、`GUA_QA_COMMIT_SHA`、`GUA_QA_TRIGGER`、`GUA_QA_OUTPUT`（出力先）、`GUA_QA_OUTPUT_MODE` を渡します。アダプターの終了コードは 0〜99 で、0 が成功を表します。範囲外の値は失敗として 1 に変換します。

- `output: "local"` が既定値です。テストが終了すると同ディレクトリの `result.json` に Run ID、プロファイル、テスト種別、検証済み SHA-256、コミット、テスト終了コードを保存し、そのパスを表示します。
- `output: "cloud"` の UI・Visual テストは、ローカルの共通レポートから Run v2 を生成します。UTC の開始・終了時刻、プロファイル、端末 GUID、対象 OS、ビルドの SHA-256、確認できたコミット、合否と終了コードを送ります。Cloud Job では Job ID と Attempt ID も含みます。UI のケース内訳と Visual の画面別結果は取得できた場合だけ送ります。チェックポイントのない Visual も v2 です。
- UI・Visual はアダプターの `cloud-run.json` を読みません。初回送信に TRX・画像本体やローカルパスは含まれません。成果物を共有する場合は別途レビューして送信します。Playtest など従来形式を使うテストでは、実行と一致する Run ID、trigger、commitSha、終了コードを含む最大 16 KiB の external-run v1 形式の `cloud-run.json` が必要です。
- `cloud` には `project` と `runnerId` を設定します。`origin` の既定値は `https://cloud.gua-project.dev/` です。独自の HTTPS 接続先は `cloud enable` と `cloud-auth store` の両方に `--origin <origin>` で指定します。Windows の Runner では、PowerShell 7 で `Read-Host -MaskInput | gua-qa cloud-auth store --project <project>` を実行して登録資格情報を保存します。同じ Windows ユーザー・接続先・プロジェクトに保存済みの資格情報は Playtest と共有されます。macOS では Runner ユーザーのキーチェーンに保存します。入力例は [README の Cloud 連携手順](../README.ja.md#gua-cloud-と連携する)を参照してください。`listen` も同じユーザーで起動し、そのキーチェーンをロック解除しておきます。どちらの OS でも同じ登録コマンドで更新できます。ローカル出力での手動実行には Cloud 設定も資格情報も不要です。

### 成果物を確認してから Run を公開する

画像などの Cloud ID を Run 本文に含めたい場合は、UI・Visual を `output: "local"` で手動実行します。成果物を確認した後、同じ `stateDirectory` と Cloud の接続設定を使って次の順に送ります。[部品画像](#ボタンとメニューを同じ-run-で比較する)は先に Run を登録してから、チェックポイントと用途を指定して共有します。

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --kind image --reviewed-sha256 <digest>
gua-qa runs send --config ./gua-qa.json --run <runId>
```

Run の初回送信時には、その Run について同じ接続先・プロジェクト・Runner が送信を完了した成果物の ID だけを本文に含めます（最大32個）。未承認のファイルや送信待ちの成果物は含めません。`output: "cloud"` は実行直後に送信します。後から承認した成果物は既存の成果物送信経路で共有でき、確定済みの Run 本文は変わりません。

Run の転送に失敗した場合は `gua-qa runs retry --config ./gua-qa.json --run <runId>` で再送できます。元の Run ディレクトリと `stateDirectory/run-outbox/` を保持してください。テストは再実行せず、同じ登録先に同じ Run ID と初回の本文を送ります。送信済みの Run は再登録しません。この機能は送信用の記録を作成する本バージョン以降の Run が対象です。転送結果は `transfer.json` に記録し、テストの合否と終了コードは保持します。Cloud Job は割当が有効な間に一時的な通信失敗を最大2回再試行します。Cloud が受理する前に割当が終了した場合、後からその割当で新規登録することはできません。

## Gua.Testing の UI テストを実行する

VSTest 対応のテストプロジェクトで使っている Gua.Testing のテストを、ビルド済み DLL のまま QA から実行できます。Runner ホストには .NET SDK が必要です。プロファイルには `test.type` に `ui`、`test.assembly` に DLL の絶対パス、`output` に `local` または `cloud` を指定します。テストアダプターや依存 DLL は通常のテスト実行時と同じ配置にしてください。

テスト自身が UI を用意する場合は、`--ui-project` に単一のターゲットフレームワークを持つ `.csproj`、またはそのファイルが 1 つあるディレクトリを渡せます。CLI が Release ビルドの出力 DLL を使ってローカルで実行し、作業ディレクトリの `artifacts/gua-qa/runs/<runId>/` に結果を保存します。[ローカルでの実行例](#ローカルだけで試す)

CLI はゲームの起動後、同じ Run の環境変数を渡して `dotnet vstest` を実行します。実ゲームを対象にする場合は、テスト側で対象ゲームの Gua コンテキストに接続します。UI のケース内訳を取得できた場合、`envelope.json` と Cloud 送信の `uiCases` に合格・失敗・スキップの全件数、先頭256件までの失敗名と取得できたファイル名・行番号を記録します。失敗名には TRX のテスト定義から取得したクラス名とメソッド名を使い、特定できない場合は「テスト名未取得」と表示します。テスト引数、フルパス、スタックトレース全文は含めません。外部 UI アダプターも `artifacts.json` に `ui-test-results` の TRX を1つ宣言すると同じ形式で集計されます。各テストの名前や失敗理由は Run ディレクトリの `ui.trx` に保存します。`envelope.json` には全体の合否と TRX の相対パス、サイズ、SHA-256 を記録します。失敗または中断したスイート、実行件数ゼロ、TRX が生成されなかった実行は失敗として扱います。

既存の UI・Visual プロファイルで Cloud 出力を有効にするには `gua-qa cloud enable --profile desktop --project <project> --runner-id <runnerId>` を実行します。接続設定がある場合は `gua-qa cloud enable --profile visual` のようにプロファイル名だけ指定できます。接続設定はファイル内の Cloud 出力プロファイルで共有します。設定ファイルは既定で作業ディレクトリの `gua-qa.json` です。`--config` で別のファイルを指定できます。

### UI テストの失敗行をリポジトリと対応付ける

`includeRepositoryPaths` の既定値は `false` です。現行の Gua Cloud は `repositoryRelativePath` に対応しています。対象プロファイルの `allowGitHubSource` と同じ階層に `"includeRepositoryPaths": true` を追加すると、GitHub 自動ジョブのコミットと Run のコミットが一致する場合に、分析ログの「UI」から失敗行をそのコミットで開けます。古い Cloud に送信する場合は、追加フィールドを受理できることを先に確認してください。

有効にすると、Git ビルドに使ったコミットの通常ファイルと TRX の絶対パスを照合します。
GitHub 自動実行ではジョブが指定したコミットが対象です。該当する場合のみ、ローカルの
`envelope.json` と Cloud Run v2 の `uiCases.failures[].location` に次のように記録します。

    { "file": "MenuTests.cs", "line": 42, "repositoryRelativePath": "tests/UI/MenuTests.cs" }

パスの起点はチェックアウトのルートで、区切りは `/` です。別の場所でビルドした DLL、
相対パスだけのフレーム、未追跡ファイルなど、対応を確認できない場合は従来のファイル名と
行番号のみを送ります。位置情報を取得できなければ `location` 自体を省略します。
後から設定を変更しても、作成済みの Run の送信・再送に含まれる位置情報は変わりません。

## Cloud ジョブと iOS

`gua-qa listen --config "$HOME/GuaQA/gua-qa.json"` は、チェックアウト外に配置した設定からプロファイルを読み込み、ジョブを待ち受けます。GitHub からのソース指定を許可する Git プロファイルにだけ `allowGitHubSource: true` を設定します。ソース指定のない手動ジョブは設定済みの SHA を使います。Ctrl+C で停止できます。Cloud の「分析ログ」で「Runner 実行履歴」から進行状況を、「UI」「Visual」からテスト結果を確認できます。

iOS は macOS の Runner 上で、`deviceId` の代わりに `"ios": { "name": "iphone", "bundleId": "com.example.game", "mode": "launch" }` を指定します。`launch` は署名済みアプリを配置して起動します。`attach` は既存のランタイムに接続します。端末は同じ stateDirectory 内で管理します。登録情報には deviceId、endpoint、trustedIsolatedLan、expectedBuild、runtimeKeyReference を記入します。鍵の参照先には既存の macOS Keychain を使います。

```sh
gua-qa device register --config gua-qa.json --name iphone --device runtime-device.json
gua-qa device update --config gua-qa.json --name iphone --device runtime-device.json
```

## CLI 終了コード

| コード | 意味 |
| --- | --- |
| 0 | 成功 |
| 1 | ゲームまたはテストアダプターが非ゼロのコードで終了しました。テストの終了コードは result.json で確認できます。 |
| 2 | コマンド、設定またはプロファイル指定が不正 |
| 3 | 成果物の取得・照合、起動、端末、出力、Cloud 通信などの実行エラー |
| 4 | 利用者による中断、または `cloud-auth register` の承認待ちタイムアウト |
| 5 | プロファイルの制限時間超過 |

## 保存した Run の解析

開発版の `gua-qa analyze --run <id> [--compare <id>]` はローカルの UI・Visual・Playtest 成果物を検証し、対象区間、欠損、フレーム数と概算料金を表示します。既定の保存先は `artifacts/gua-qa` です。プロファイルで実行した場合は同じ `--config`、または `--state-directory` に保存先を指定してください。録画には PATH 上の ffmpeg と ffprobe を使用します。

```sh
gua-qa analyze --config ./gua-qa.json --run <id>
gua-qa analyze --config ./gua-qa.json --run <id> --compare <baselineId> --fps 2
gua-qa analyze --config ./gua-qa.json --run <id> --events input,state,checkpoint --before-seconds 5 --after-seconds 60 --audio
```

上の例はオフラインの見積もりです。**`--allow-external-ai` を付けると、選択した画像・フレームと `--audio` で許可した音声を OpenAI に送信し、利用者の API アカウントに料金が発生します。** 端末で `GUA_QA_OPENAI_API_KEY` を設定してください。自動解析は既定で無効です。手元の `run` の末尾に `--analyze` と解析オプションを指定すると、元のテスト終了コードを維持したまま実行後に処理します。

結果は `stateDirectory/analysis/<analysisId>.json` に保存します。Cloud への共有は別途承認が必要です。[入力形式、料金の計算、解析範囲の読み方、送信・再送手順](local-analysis.md)を確認してください。

## ローカルレポート

テストが終了すると、CLI は `stateDirectory/runs/<runId>/` に従来の `result.json` と共通レポート `envelope.json` を保存します。共通レポートの `schemaVersion` は 1 です。テスト種別、プロファイル、端末 ID、対象 OS、ビルドの SHA-256、開始・終了時刻（UTC）、終了コードと合否を記録します。コミットが特定できる場合は `commitSha`、Cloud から割り当てられた場合は `jobId` と `attemptId` も記録します。

UI ツリー、Visual の比較画像、Playtest のトレースなどは、アダプターが `GUA_QA_OUTPUT` 内に保存します。共通レポートに参照を載せたい場合は、成果物を書き終えてから同じディレクトリに `artifacts.json` を作成します。内容は次の形式の配列です。`runId` には `GUA_QA_RUN_ID` の値を使い、`bytes` と `sha256` は実際のファイルから求めます。次の例は空のトレースファイルを表します。

```json
[{"runId":"0123456789abcdef0123456789abcdef","kind":"trace","path":"playtest/trace.jsonl","bytes":0,"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}]
```

パスは出力ディレクトリを起点とし、区切りには `/` を使います。CLI は各ファイルのサイズと SHA-256 を照合します。リンクやディレクトリ外を指す参照、内容が一致しない参照はエラーになります。マニフェストを省略すると成果物参照は空になります。

転送状態は `transfer.json` で確認できます。ローカル保存のみの場合は `LocalOnly`、Cloud 送信開始時は `Pending`、受理を確認した場合は `Submitted`、送信処理が失敗した場合は `Failed` です。UI・Visual の送信には Run v2 を使用します。成果物はローカルに保存され、送信状態が変わっても記録済みの合否は保持されます。

## 承認済みの成果物を Cloud に送る

管理者がファイルの内容と送信先を確認した後、Run の `envelope.json` に記録された `runId`、成果物の `kind` と `sha256` を指定して送信します。設定の `cloud` に登録済みの接続先、プロジェクト、Runner ID が必要です。送信に成功すると Cloud の成果物 ID を表示します。

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --kind report --reviewed-sha256 <sha256>
gua-qa artifacts retry --config ./gua-qa.json
```

- `report` は 4 KiB 以下の Cloud 用結果 JSON です。UTF-8 で `runId`、`status`、`reason`、`origin`、`postProcessingComplete` の順に記録します。値は Cloud の列挙値に従い、余分なフィールド、空白、改行、BOM は送信前に拒否します。
- `log` は Gua のログの発生順とレベルを追うための JSON 配列です。Cloud スキーマ 11 以降で利用できます。各要素は `{"sequence":3,"level":"warn"}` の形式で、連番は正の整数で昇順、レベルは trace・debug・info・warn・error のいずれかです。1ファイルの上限は 1,024 件かつ 64 KiB です。本文や追加フィールドを含むファイルは送信前に拒否します。
- `video` は 64 MiB 以下の非断片化 MP4 です。共有する映像・音声を再生し、字幕、メタデータ、映り込んだ認証情報や私有データを除いてから、確認したファイルのハッシュを指定してください。CLI はコンテナの構造を検査します。
- `image` は Visual の実画像、期待画像、差分画像を対象とします。Cloud の画像対応版（スキーマ 10）が必要です。8 MiB 以下かつ 16,777,216 画素以下の 8 ビット PNG で、グレースケールまたは RGB（アルファ付きも可）を使用できます。テキスト等の追加チャンクとインターレースは受け付けません。画像を開いて写り込みを確認したら、`--kind image --reviewed-sha256 <確認した画像のSHA-256>` を指定します。送信時に表示された成果物 ID を使って、プロジェクトメンバーが非公開画像を取得できます。
- `retry` は同じ接続先・プロジェクト・Runner に対して承認済みの未完了分を再送します。内容が変わったファイルは再送時の照合で拒否されます。応答を失った場合も同じ予約から再開します。再送する間は元の Run ディレクトリと成果物を保持してください。

成果物の送信記録は `stateDirectory/artifact-outbox/` に保存します。Run の合否やサマリーの転送状態は個別の添付送信とは独立しています。元のログ本文はローカルに保持されます。

.NET アダプターでは、次のように共有用ファイルを作成できます。書き込み後に `kind: "log"`、相対パス、サイズ、SHA-256 を Run の `artifacts.json` に登録します。管理者が共有用ファイルを確認し、`artifacts send` に `--kind log` とそのハッシュを指定すると送信されます。

```csharp
using var logs = System.Text.Json.JsonDocument.Parse(context.GetLogsJson());
var bytes = Gua.Cloud.Client.ShareableLog.FromGuaLogs(logs.RootElement);
await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "shareable-log.json"), bytes);
```

## Playtest の録画と履歴を選んで共有する

### 保存済み Run の取り込み

開発版の [`gua-qa playtest`](playtest-cloud.md) は、Playtest の保存済み Run や録画の引き渡しを、ゲームの再起動なしで取り込みます。`import` ではローカルに保存し、`preview` で共有するサマリーを確認します。`--progress` で到達点、`--recording` で動画と索引を追加します。操作は `--actions`、Game State は `--states` でそれぞれ選択します。送信には Runner の承認ファイルが必要です。コマンド一覧は `gua-qa playtest --help` で確認できます。

### QA のアダプターで実行する場合

`test.type` が `playtest` で [4 文書のマニフェスト](reporting.md)を使うと、QA は Playtest の `result.json` を保持します。`output: "local"` なら保存だけ、`"cloud"` なら `cloud-run.json` の v1 サマリーだけを送ります。サマリーの通信失敗時は `gua-qa runs retry --config ./gua-qa.json --run <runId>` を使います。

録画許可と共有許可は別です。[録画対応の Cloud](review-contract.md) に動画の SHA-256 を申告する許可があれば、実行前にプロファイルの `declarePlaytestRecording` を `true` にします。既定は `false` です。登録後に申告を追加することはできません。動画本体を転送するときは、送信済みサマリーと同じ Runner で、レビュー済みのファイルを列挙した[共有許可ファイル](reporting.md#添付の共有許可)を用意します。初回は `send`、中断後は `retry` を使います。

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --playtest-approval ./review/approval.json
gua-qa artifacts retry --config ./gua-qa.json --run <runId> --playtest-approval ./review/approval.json
```

動画と時刻索引は一組です。行動履歴と Game State は個別に除外できます。許可ファイルを削除するか、プロファイルを `local` に戻すと次の転送を停止できます。共有済みデータの削除は別途必要です。通常の `artifacts retry --config <file>` で Playtest の添付は送られません。

## Visual テストの基準画像をローカルで管理する

`type: "visual"` のテストには、基準画像を選ぶための `baseline` を指定できます。`name` は比較する画面、`environment` は OS やレンダラーなどの組み合わせ、`width` と `height` はピクセル数です。この4項目が一致する画像のうち、最後に承認した版を使います。特定の承認済み版に固定する場合は、同じオブジェクトに `sha256` を指定してください。

```json
{
  "type": "visual",
  "executable": "/opt/qa/visual-adapter",
  "baseline": { "name": "title", "environment": "linux-vulkan", "width": 1280, "height": 720 }
}
```

### 画像を見て承認する（開発版）

```sh
gua-qa run desktop
gua-qa baseline review desktop
gua-qa run desktop
```

初回は基準画像がないため、撮影後に終了コード 1 になります。`baseline review` は対象プロファイルで直近に完了した Visual Run の実測画像を表示します。対象が1件なら `desktop` を省略できます。複数画面の場合は一覧から1件選びます。特定の画像は `gua-qa baseline review desktop --run <Run ID> --checkpoint settings-open` で指定します。

一時的なローカル HTML をブラウザーで開きます。画像をクリックして原寸を確認し、基準として採用する場合だけ6桁の確認コードを端末に入力します。Enter だけなら中止します。`--no-open` を付けるとプレビューのパスだけを表示します。CLI は画像のハッシュと寸法を照合し、確認中に画像や設定が変わった場合は保存しません。承認先はローカルのみで、Cloud への送信はありません。プロファイルの `sha256` 固定がある場合はその値が引き続き優先されます。

単画面では、アダプターが成果物として登録した `actual.png` と、比較名・環境を照合できる `comparison.json` が必要です。CI では次の明示的な承認方法を使います。

### 確認済みハッシュを指定して承認する

1. プロファイルを準備し、`gua-qa run --config ./gua-qa.json --profile desktop` で実行します。基準画像が欠けている場合もアダプターを起動して比較用の画像を採取し、Run を失敗として記録します。
2. 出力された `actual.png` を開き、期待する画面と寸法であることを確認します。次のコマンドで、その画像をプロファイルのキーに対して承認します。CLI は指定した SHA-256 と PNG ヘッダーの寸法を照合します。
3. 同じプロファイルを再実行します。承認した画像は `stateDirectory/baselines/` に版ごとに保存されます。各 Run は専用のコピーを使い、共通レポートの `approved-baseline` に使用した版の SHA-256 が残ります。

```powershell
$png = './actual.png'
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $png).Hash
gua-qa baseline approve --config ./gua-qa.json --profile desktop --png $png --reviewed-sha256 $sha
```

アダプターでは `GUA_QA_BASELINE_DIRECTORY` を `ScreenshotOptions.BaselineDirectory`、`GUA_QA_BASELINE_VARIANT` を `BaselineVariant`、`GUA_QA_BASELINE_NAME` を比較名として `GuaVisualAssertions.ExpectScreenshotAsync` に渡します。通常の比較では `UpdateBaselines` は既定値の false を使います。

### 1回のゲーム起動で複数の画面を比較する

#### 自作ゲーム用のプロファイルを作成する

ビルド済みのデスクトップゲームと、そのゲームを操作・撮影する Visual アダプターを用意します。画面遷移や撮影前の待機条件はアダプターに実装します。自作ゲームに `New-Profile.ps1` は不要です。

開発版では、次のコマンドで3画面の比較を設定できます。パスと撮影条件を自分のゲームに合わせてください。

```sh
gua-qa init C:/Games/MyGame/MyGame.exe --name desktop --type visual --adapter C:/Tools/MyVisualAdapter.exe --environment windows-gl --width 640 --height 360 --checkpoints title,settings-open,pause-menu
gua-qa run desktop
```

初回は `gua-qa baseline review desktop` で各画像を確認・承認してから再実行します。

手動で設定する場合は、次の例を `gua-qa.json` として保存します。既存の設定に追加する場合は、`profiles` に `desktop` の項目を追加し、既存の `productRoot` に合わせてパスを調整します。

```json
{
  "schemaVersion": 1,
  "productRoot": "C:/Games/MyGame",
  "stateDirectory": "C:/GuaQA/state",
  "profiles": {
    "desktop": {
      "deviceId": "2483bcf5-ba22-47de-acb5-07d851110869",
      "source": {
        "provider": "existing",
        "productPath": "MyGame.exe",
        "entryPoint": "MyGame.exe",
        "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
      },
      "test": {
        "type": "visual",
        "executable": "C:/Tools/MyVisualAdapter.exe",
        "scenario": {
          "environment": "windows-gl",
          "width": 640,
          "height": 360,
          "checkpoints": [{"id":"title"}, {"id":"settings-open"}, {"id":"pause-menu"}]
        }
      },
      "output": "local"
    }
  }
}
```

1. [プロファイル](#プロファイル)の説明に従って保存先と端末の固定 UUID を設定します。`productPath` と `entryPoint` は `productRoot` からの相対パスです。例の `sha256` はダミーなので、起動ファイルの実際の SHA-256 に置き換えます。
2. `test.executable` にアダプターの絶対パスを指定します。`test.scenario` の環境名、解像度、チェックポイントの ID と順序を撮影内容に合わせます。ID はシナリオ内で一意にします。個別に承認版を固定する場合は該当項目に `sha256` を追加します。単画面用の `test.baseline` とは併用できません。
3. 設定を検証し、`profiles` のキーを `--profile` に指定して実行します。

```sh
gua-qa validate --config ./gua-qa.json
gua-qa run --config ./gua-qa.json --profile desktop
```

基準画像がない場合は、`envelope.json` の `visualCheckpoints` で `baseline_missing` の項目を確認します。各 `actual.png` を確認し、次の例の Run ID、チェックポイント ID、画像の SHA-256 を置き換えて承認してから再実行します。

```sh
gua-qa baseline approve --config ./gua-qa.json --profile desktop --run <runId> --checkpoint settings-open --reviewed-sha256 <sha256>
```

#### アダプター契約と Cloud 出力

CLI は `GUA_QA_VISUAL_PLAN` に JSON ファイルの絶対パスを渡します。配列の各要素は `id`、比較名 `name`、`variant`、準備できた基準画像の `sha256`（欠損時は null）を持ちます。比較には共通の `GUA_QA_BASELINE_DIRECTORY` を使います。各チェックポイントの比較 JSON と画像を `visual/check-<id>/` 以下に保存し、通常の `artifacts.json` に宣言します。比較 JSON の kind は `comparison`、画像は `image` です。到達・撮影失敗の詳細は同ディレクトリ直下の `unreachable.txt` または `capture_failed.txt` として登録します。欠損・画素差分・寸法不一致の後は比較を続け、到達・撮影失敗の後は打ち切ります。

Cloud 出力では Run v2 に `visualCheckpoints` を含めます。画像は自動送信されません。送信済み Run に画像を関連付けるには、内容を確認した画像の SHA-256 と、対応するチェックポイント ID、用途（`actual`、`expected`、`diff`）を指定します。`expected` には比較で使った基準画像のハッシュが必要です。

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --checkpoint settings-open --role actual --reviewed-sha256 <sha256>
gua-qa artifacts retry --config ./gua-qa.json
```

`retry` は中断時だけ使用します。画像の共有・位置コメント・基準画像の承認は別々の操作です。

#### SettingsVisual サンプル専用のセットアップと実行

以下はリポジトリ直下でサンプルを試す場合だけの手順です。`New-Profile.ps1` は新しいフォルダーにサンプルゲームとアドオンをコピーし、Godot でインポートしてから、`desktop` を含む `gua-qa.json` を生成します。`$config` にはそのファイルのパスが入ります。

[SettingsVisual](../examples/SettingsVisual/Program.cs) は、同じゲームプロセスと接続を使ってタイトル、設定、ポーズを順に比較します。各場面の操作と待機条件はアダプターに書きます。設定画面ではフェードが完了して見出しが表示されるのを待ち、各場面に到達した時点より新しいフレームを撮影します。

.NET 10 SDK、PowerShell 7、デスクトップ描画が可能な Godot 4.7 と [Gua 1.5.0 の Godot アドオン](https://github.com/gua-project/gua/releases/tag/gua-v1.5.0) を用意してください。`gua-godot-addon-v1.5.0.zip` を展開し、次の例のパスを手元のものに置き換えます。Windows では Godot 本体の exe を指定します（`_console.exe` は別プロセスを起動するため使えません）。

```powershell
dotnet build Gua.QA.slnx -c Release
$config = ./examples/SettingsVisual/New-Profile.ps1 -Directory ./settings-demo -Godot C:/Godot/Godot_v4.7-stable_win64.exe -GuaAddon C:/Gua/addons/gua
gua-qa run --config $config --profile desktop
```

初回の終了コードは 1 です。表示された `result.json` と同じディレクトリの `envelope.json` に、3件の `visualCheckpoints` が順番に残ります。それぞれの理由が `baseline_missing` であることを確認します。開発版では `gua-qa baseline review --config $config` を3回実行し、各画面を1件ずつ承認できます。確認済みハッシュを指定する場合は次の手順を使います。

```powershell
$run = Get-Content -Raw '<path-to-envelope.json>' | ConvertFrom-Json
$run.visualCheckpoints | Select-Object id,status,reason,differentPixels
# 各チェックポイントの artifacts にある actual.png を開いて内容を確認する。
# 次の2行は画像のパスと ID を合わせて3件分繰り返す。
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath '<path-to-reviewed-actual.png>').Hash
gua-qa baseline approve --config $config --profile desktop --run $run.runId --checkpoint settings-open --reviewed-sha256 $sha
gua-qa run --config $config --profile desktop
```

3件とも承認すると同じ環境での再実行は成功します。設定ファイルの `gameArguments` の末尾に `"--changed"` を追加して再実行すると、設定画面だけに画素差分が生じます。内訳は `matched / pixel_difference / matched` で、Run 全体は失敗します。各項目から実画像・差分画像などの成果物、使用した基準画像の SHA-256 を確認できます。状態に到達できなかった場合はその項目が `unreachable`、以降は `not_run` です。撮影中のエラーは `capture_failed` として区別します。

実機検証は `python scripts/test-settings-visual.py --godot <Godot本体> --addon <addons/gua>` で実行できます。ポート 18765 が使用中なら `--port`、プロファイル生成時は `-Port` で変更できます。

### ボタンとメニューを同じ Run で比較する

SettingsVisual サンプルで試す場合は、このブランチの CLI をビルドし、上の `New-Profile.ps1` に `-Components` を追加して新しいフォルダーに生成します。`settings-open` と `pause-menu` の間に、次のような部品チェックポイントが入ります。全画面の 3 件と合わせて 6 件を比較します。

```json
[
  {"id":"menu","target":{"id":"settings-menu","state":"open","width":480,"height":240}},
  {"id":"start","target":{"id":"start-game","state":"normal","width":160,"height":40}},
  {"id":"confirm","target":{"id":"confirm","state":"disabled","width":160,"height":40}}
]
```

`scenario.width/height` はスクリーンショット全体、`target.width/height` は切り出し後の物理ピクセル数です。論理座標と画像が異なる場合は `scenario.viewport` を指定します。例えば 1320×740 の画像内に 640×360 の UI を 2 倍で描画した場合は `{"logicalWidth":640,"logicalHeight":360,"x":20,"y":10,"width":1280,"height":720}` です。160×40 のボタンは 320×80 と指定します。

[サンプルアダプター](../examples/SettingsVisual/ComponentCapture.cs)は、表示状態と矩形の安定を確認し、描画済み画像をメモリ上で切り出します。矩形内の重なりは写ります。部品の取得に失敗したときに全画面で代用しません。`envelope.json` の `visualCheckpoints[]` には `component.crop` または `component.failure`、取得できた画像の `images.actual/expected/diff` を保存します。`target` のないシナリオは従来の形式です。

部品を含む Run では、CLI が `result.json` と同じ場所に `visual-review.html` を作ります。ブラウザーで開くと、オフラインで全画面と部品の基準画像・実測画像・差分を見比べられます。画像を選ぶと元の PNG を開き、下の「SHA-256」でハッシュを確認できます。ローカルの基準画像は `baseline approve --checkpoint <id>` で承認します。

Cloud で共有する場合は、先に[受信側の対応](review-contract.md#run-v2-の追加情報)を確認してください。`output: "local"` で実行した場合は次の 1 行目で Run を登録します。2 行目は、決定ボタンの実測画像を開き、共有してよい内容とハッシュを確認した後に実行します。

```powershell
gua-qa runs send --config ./gua-qa.json --run <runId>
gua-qa artifacts send --config ./gua-qa.json --run <runId> --checkpoint confirm --role actual --reviewed-sha256 <sha256>
```

基準画像と差分画像は必要なものだけ `expected`、`diff` として個別に共有します。分析ログの「レビュー」で対象画像を選び、画像内をドラッグしてコメントを残せます。基準画像の承認は「Visual」で別に行います。

`python scripts/test-settings-visual.py --godot <Godot本体> --addon <addons/gua> --components` で動く背景、文字のはみ出し、状態違い、描画が安定しない場合を検証できます。

### Cloud でレビューした基準画像を取り込む

1. 実測画像 `actual.png` を開いて確認します。チェックポイントがあれば送信済み Run に上記の `artifacts send --checkpoint` で画像を関連付けます。単画面の場合は[画像、Run の順で送信](#成果物を確認してから-run-を公開する)できます。
2. 管理者または開発者として「分析ログ」→「Visual」で Run 詳細を開き、実測画像の「この画像を基準画像として確認・承認」を選びます。画像・寸法・元コミット・基準ブランチを確認して承認します。部品の場合、基準画像名 `component.baselineName` と環境名は登録済みの値に固定されます。全画面はプロファイルに合わせて基準画像名（シナリオの場合はチェックポイント ID）と環境名を指定します。
3. 「現在の承認記録を保存」で QA 用の `approval.json` を取得し、画像を `baseline.png` として保存します。同じ Cloud プロジェクトを設定した Runner で次のコマンドを実行します。シナリオの場合は `baseline import` に `--checkpoint <id>` を追加します。

```powershell
gua-qa baseline import --config ./gua-qa.json --profile desktop --png ./baseline.png --approval ./approval.json
gua-qa run --config ./gua-qa.json --profile desktop
```

CLI は承認記録のプロジェクト・基準画像名・環境名・寸法を設定と照合し、さらに PNG の寸法と SHA-256 を検証してローカルキャッシュに保存します。承認記録の取得元は操作者が確認してください。取り込み後の比較はオフラインでも実行できます。Cloud で差し替えた基準画像を使うには、新しい承認を取り込みます。プロファイルで `sha256` を固定している場合、その指定が優先されます。

### PR のマージ先に対応する Visual 基準画像

PR 実行では Cloud がマージ先を指定します。たとえば同じプロファイル・画面でも、`main` 向け PR は `main`、`release/1.x` 向け PR は `release/1.x` の承認済み画像と比較します。テスト対象の `source.ref` と `source.commitSha` はそのままビルドに使います。Runner はマージ先や元コミットをこれらの値から推測しません。

手動実行で同じ比較を行うには、プロファイルの `test.scenario` に次の値を設定します。

```json
{
  "environment": "windows-gl",
  "width": 640,
  "height": 360,
  "baselineBranch": "main",
  "checkpoints": [{ "id": "settings-open" }]
}
```

リリース用プロファイルでは `"baselineBranch": "release/1.x"` に変更します。単画面の `test.baseline` にも同じフィールドを指定できます。指定を省略した既存プロファイルは従来のローカルキャッシュと承認コマンドを使います。手動実行は指定ブランチでローカル承認・取り込み済みの版を優先し、固定したい場合は従来どおり `sha256` を指定します。ブランチを指定し、該当版がローカルになく、Cloud 接続を設定している場合は承認記録と PNG を問い合わせます。

基準がなくてもテストは画面を撮影します。`envelope.json` の `visualCheckpoints[]` で対象ブランチと `baselineFailure` を確認してください。

| baselineFailure | 対応 |
| --- | --- |
| `unapproved` | このブランチ・画面・環境・解像度の承認がありません。保存された `actual.png` をレビューし、対象ブランチに承認してから新しいジョブを開始します。 |
| `fetch_failed` | 固定版を取得できません。接続先、資格情報、固定版の保管状況を確認します。 |
| `verification_failed` | 承認記録または画像の検証に失敗しました。ブランチ、成果物 ID、元コミット、寸法、ダイジェストを確認します。 |

別ブランチやブランチ未指定の画像には切り替えません。比較できた場合は `baselineSha256`、`baselineBranch`、承認記録に含まれる `baselineSourceCommitSha` を記録します。ローカル PNG を直接承認した場合、元コミットは不明です。Cloud に送るのは判定とこれらのメタデータです。実画像やローカルパスは自動送信しません。

#### Runner と Cloud の固定版取得契約

現行の Gua Cloud は [ブランチ別の承認と固定版取得](https://github.com/gua-project/gua-cloud/blob/main/docs/artifacts.md) に対応しています。

* PR ジョブの初回 claim で Cloud が `baselineBranch` と `baselines` を固定します。各要素は `name, environment, width, height, artifact, sha256, sourceCommitSha` を持ち、検証可能な40桁の元コミットがある承認版だけが対象です。該当する画面がなければ未承認です。再試行にも同じ一覧を使います。
* Runner は `baselines:read` トークンで `GET /api/v1/projects/{project}/runner/baselines/{name}/{environment}/{width}/{height}` を呼びます。クエリには URL エンコードした `baselineBranch` と、固定版なら `artifact` と `sha256` を含めます。手動で SHA-256 のみ指定した場合はその版の承認を要求します。
* 応答は既存の承認 JSON に `baselineBranch` と `sourceCommitSha` を追加した形式です。Runner はその記録の成果物 ID とダイジェストを指定し、同じ GET に `format=png` を追加して画像を取得します。固定版の取得が 404 でも現在の承認を引き直しません。
* QA は Run v2 の `visualCheckpoints[]` に `reason` と、取得できた `baselineBranch`、`baselineSha256`、`baselineSourceCommit` を送ります。ローカルの `baselineSourceCommitSha` が送信時の `baselineSourceCommit` に対応します。`baselineFailure` はローカルの `envelope.json` で確認してください。
