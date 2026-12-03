# gua-qa CLI

`gua-qa` は .NET 10 のツールだ。Runner 管理者が用意した `gua-qa.json` からプロファイルを選択し、取得、ビルド、端末予約、起動、テスト、結果保存を実行する。[設定スキーマ v1](schemas/gua-qa-v1.schema.json) はツールにも同梱される。

## ローカルだけで試す

リポジトリ直下で PowerShell 7 を使用する。以下はソースからパッケージを作成し、既にインストールされている .NET を検証対象として起動する例だ。サンプル生成スクリプトが実行ファイルのパス・SHA-256・端末 UUID を設定する。新しいディレクトリを指定すれば既存の設定を上書きせずに試せる。

```powershell
dotnet pack src/Gua.QA.Cli -c Release -o artifacts
dotnet tool install Gua.QA.Cli --source ./artifacts --prerelease --tool-path ./artifacts/tools
$config = ./examples/New-LocalProfile.ps1 -Directory ./artifacts/local-example
./artifacts/tools/gua-qa validate --config $config
./artifacts/tools/gua-qa run --config $config --profile desktop
```

`validate` は設定の形式と組み合わせを検査する。実ファイル・ハッシュ・資格情報・端末の照合は使用時に行う。`gua-qa schema` でインストール済みバージョンのスキーマを取り出せる。`--version` はツールの版を表示する。

## プロファイル

設定は Runner 管理者が管理するローカルファイルだ。特に `listen` には、ジョブが取得するゲームの checkout とは別の、管理者が書き込める場所のファイルを渡す。実行ツール、アダプター、許可ルートはこの設定で確定する。設定ファイルに秘密情報を記載する必要はない。

- `schemaVersion` は整数の `1`。`productRoot` は承認済み成果物ルート、`stateDirectory` は Runner が継続使用する作業ルート。どちらも絶対パスを指定する。
- `profiles` のキーが CLI と Cloud で指定するプロファイル ID。各プロファイルで `source`、`test`、端末を指定する。`timeoutSeconds` はビルドからテストまでの制限で、既定は300秒。
- デスクトップでは `deviceId` に固定 UUID を指定し、`gameArguments` は引数の配列で渡す。iOS は後述の `ios` を使う。

| source.provider | 追加の設定 |
| --- | --- |
| existing | `productPath` と `entryPoint` はともに productRoot 相対。`sha256` は起動ファイルの SHA-256。`commitSha` は任意。 |
| ci | `archive` は HTTPS の ZIP URL。`archiveSha256` は ZIP 全体の SHA-256。`entryPoint` は展開先からの相対パス。`commitSha` は任意。 |
| godot | `repository`、`trustedRef`、`commitSha` に加え、Godot の `editor` の絶対パスと `preset` を指定する。 |
| unity | 同じ Git 設定に `editor` の絶対パスと `target`（windows64 または linux64）を指定する。Godot・Unity の `projectDirectory` は checkout 相対で、既定はルート。 |
| custom | 同じ Git 設定にローカルの `registryFile` の絶対パスと `commandId` を指定する。[コマンド登録例](../README.md#unity独自コマンドci-成果物) |

Git の `repository` はローカルの絶対パスまたは GitHub HTTPS URL、`trustedRef` は refs/heads/ または refs/tags/ から始まる ref、`commitSha` は40桁の固定 SHA を使う。

## テスト種別と出力

`test: { "type": "process" }` は起動したデスクトッププロセスの終了を待ち、終了コードを取得する。`ui`・`visual`・`playtest` では、ホストにインストールした製品アダプターの絶対パスを `test.executable`、その製品のテスト定義・オプションを `test.arguments` に配列で指定する。シナリオや画像比較条件の記法は各製品が管理する。製品との正式な統合は #13・#14・#16 で追跡する。

アダプターの作業ディレクトリは Run 専用の `stateDirectory/runs/<runId>/`。CLI は環境変数 `GUA_QA_RUN_ID`、`GUA_QA_DEVICE_ID`、デスクトップの `GUA_QA_PROCESS_ID`、`GUA_QA_PRODUCT`、`GUA_QA_BUILD_SHA256`、`GUA_QA_COMMIT_SHA`、`GUA_QA_TRIGGER`、`GUA_QA_OUTPUT`（出力先）、`GUA_QA_OUTPUT_MODE` を渡す。アダプターは 0〜99 で終了し、0 を成功とする。範囲外は失敗の 1 に正規化する。

- `output: "local"` が既定だ。テストが終了すると同ディレクトリの `result.json` に Run ID、プロファイル、テスト種別、検証済み SHA-256、コミット、テスト終了コードを保存し、そのパスを表示する。
- `output: "cloud"` は製品アダプター用だ。ローカル結果を保存したうえで、アダプターが同ディレクトリに生成した `cloud-run.json` を既存の Cloud Run API に送る。現時点で受理されるのは既存の external-run v1 形式で、runId、trigger、commitSha、終了コードは実際の実行と一致させる。送信対象は最大16 KiB の Run メタデータ。ゲーム、ログ、スクリーンショットなどのファイル転送は行わない。共通レポートと再送は #11・#12、Cloud Analytics の UI・Visual 対応は #15 で扱う。
- `cloud` には `origin`（HTTPS）、`project`、`runnerId` を設定する。CLI からの Cloud 接続は既存の Windows Runner 資格情報ストアを使用する。ローカル出力での手動実行には Cloud 設定も資格情報も不要だ。

## Cloud ジョブと iOS

`gua-qa listen --config gua-qa.json` は #8 の Worker に登録プロファイルを渡して待ち受ける。GitHub の自動ジョブを許可する Git プロファイルにだけ `allowGitHubSource: true` を設定する。手動ジョブは設定済み SHA を使う。Ctrl+C で停止する。

iOS は macOS の Runner 上で、`deviceId` の代わりに `"ios": { "name": "iphone", "bundleId": "com.example.game", "mode": "launch" }` を指定する。`launch` は署名済みアプリを配置して起動、`attach` は既存ランタイムに接続する。端末は同じ stateDirectory 内で管理する。登録情報には deviceId、endpoint、trustedIsolatedLan、expectedBuild、runtimeKeyReference を記入する。鍵参照先は既存の macOS Keychain を使う。

```sh
gua-qa device register --config gua-qa.json --name iphone --device runtime-device.json
gua-qa device update --config gua-qa.json --name iphone --device runtime-device.json
```

## CLI 終了コード

| コード | 意味 |
| --- | --- |
| 0 | 成功 |
| 1 | ゲームまたはテストアダプターが非ゼロで終了。テストの終了コードは result.json を参照 |
| 2 | コマンド、設定またはプロファイル指定が不正 |
| 3 | 成果物の取得・照合、起動、端末、出力、Cloud 通信などの実行エラー |
| 4 | 利用者による中断 |
| 5 | プロファイルの制限時間超過 |
