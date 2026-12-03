# Gua QA

Shared execution and reporting infrastructure for the Gua ecosystem. .NET 10 / MIT.

## Development

```sh
dotnet restore Gua.QA.slnx
dotnet build Gua.QA.slnx -c Release
dotnet test Gua.QA.slnx -c Release
dotnet pack Gua.QA.slnx -c Release -o artifacts
```

## Packages

- `Gua.Execution`: independent library
- `Gua.Execution.Godot`: `Gua.Execution`
- `Gua.Execution.Unity`: `Gua.Execution`
- `Gua.Execution.Custom`: `Gua.Execution`
- `Gua.Cloud.Client`: independent library
- `Gua.Execution.Cloud`: `Gua.Execution`, `Gua.Cloud.Client`
- `Gua.QA.Runner`: `Gua.Execution`, `Gua.Execution.Cloud`
- `Gua.QA.Cli`: `Gua.Execution`
- `Gua.Reporting`: independent library
- `Gua.Reporting.Cloud`: `Gua.Reporting`, `Gua.Cloud.Client`

The projects are initially library scaffolds, not working providers or CLI tools. Runner and CLI are composition roots; no production project may reference either. The architecture test checks the declared project-reference graph. UI, Visual and Playtest remain independent products.

The default package version is 0.1.0-alpha.1. Override VersionPrefix and VersionSuffix in an individual project for independent releases. Pack one project with `dotnet pack src/Gua.Execution/Gua.Execution.csproj -c Release`. Release dependencies before dependents, and verify dependency versions in the generated NuGet manifests. CI builds, tests and packs on all three OSes; it never pushes packages to NuGet automatically. Actual publishing is tracked in #10.

Related: #1, #3–#12. Integration and executable entry points are implemented in later issues.

移植先と残置先、Cloud API、実行 ID と成果物の受け渡し、参照切替の手順は [Playtest 移植契約](docs/playtest-migration.md) を参照。

## 共通実行と端末管理

`Gua.Execution.ExecutionHost.RunAsync` は、固定コミットをビルドする `GitBuild` とビルド済みの `ExistingProduct` を同じ入口で受け取る。管理者が指定したルート内で起動対象の SHA-256 を照合し、端末 UUID を予約する。Launch は配布して起動し、Attach は既存プロセス、AttachRuntime は登録済み端末の接続先を使う。テストアダプターは検証済みの成果物とセッションを受け取り、製品固有の判定結果を返す。Provider とアダプターは処理中のキャンセルトークンを監視する。

iOS ではホストが署名と Bundle ID を確認し、Xcode で配置する。端末名の登録・更新はランタイム鍵による認証と期待ビルドの照合後に確定する。平文 WS は隔離 LAN を明示したプロファイルで利用できる。Keychain の鍵はホスト側で解決し、登録ファイルには参照名を保存する。

終了時にホストが起動したプロセスと接続を解放する。ホストの異常終了、端末操作の応答喪失、cleanup 失敗で予約が残った場合は、担当者が端末とプロセスの状態を確認して予約ディレクトリの該当 UUID の `.lock` を解除する。

受入条件は [QA #4](https://github.com/gua-project/gua-qa/issues/4)、移植契約は [QA #3](https://github.com/gua-project/gua-qa/issues/3)、Playtest の呼び出し元切替は [Playtest #90](https://github.com/gua-project/gua-playtest/issues/90) を参照。
