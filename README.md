# Gua QA

> **0.1.0-alpha.1 について**　このリリースは完全に未完成で、動作しません。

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
- `Gua.QA.Cli`: .NET tool combining `Gua.QA.Runner` with `Gua.Reporting` and the Godot, Unity and Custom providers
- `Gua.Reporting`: independent library
- `Gua.Reporting.Cloud`: `Gua.Reporting`, `Gua.Cloud.Client`

The CLI composes the Runner. Shared packages do not depend on either entry point. The architecture test checks the declared project-reference graph. UI, Visual and Playtest remain independent products.

The default package version is 0.1.0-alpha.1. Override VersionPrefix and VersionSuffix in an individual project for independent releases. Pack one project with `dotnet pack src/Gua.Execution/Gua.Execution.csproj -c Release`. Release dependencies before dependents, and verify dependency versions in the generated NuGet manifests. CI builds, tests and packs on all three OSes; it never pushes packages to NuGet automatically. Actual publishing is tracked in #10.

See [the CLI guide](docs/cli.md) for installation, configuration and exit codes. Package publication is tracked in #10.

移植先と残置先、Cloud API、実行 ID と成果物の受け渡し、参照切替の手順は [Playtest 移植契約](docs/playtest-migration.md) を参照。

## 共通実行と端末管理

`Gua.Execution.ExecutionHost.RunAsync` は、固定コミットをビルドする `GitBuild` とビルド済みの `ExistingProduct` を同じ入口で受け取る。管理者が指定したルート内で起動対象の SHA-256 を照合し、端末 UUID を予約する。Launch は配布して起動し、Attach は既存プロセス、AttachRuntime は登録済み端末の接続先を使う。テストアダプターは検証済みの成果物とセッションを受け取り、製品固有の判定結果を返す。Provider とアダプターは処理中のキャンセルトークンを監視する。

iOS ではホストが署名と Bundle ID を確認し、Xcode で配置する。端末名の登録・更新はランタイム鍵による認証と期待ビルドの照合後に確定する。平文 WS は隔離 LAN を明示したプロファイルで利用できる。Keychain の鍵はホスト側で解決し、登録ファイルには参照名を保存する。

終了時にホストが起動したプロセスと接続を解放する。ホストの異常終了、端末操作の応答喪失、cleanup 失敗で予約が残った場合は、担当者が端末とプロセスの状態を確認して予約ディレクトリの該当 UUID の `.lock` を解除する。

受入条件は [QA #4](https://github.com/gua-project/gua-qa/issues/4)、移植契約は [QA #3](https://github.com/gua-project/gua-qa/issues/3)、Playtest の呼び出し元切替は [Playtest #90](https://github.com/gua-project/gua-playtest/issues/90) を参照。

## Godot Windows Desktop

Windows ホストで Godot の Windows Desktop preset を release export する。Runner 側に Godot エディターと同じ版の Windows export template を用意し、ゲーム側には `project.godot` と `export_presets.cfg` を置く。`ProjectDirectory` は checkout からの相対パスで、省略時はリポジトリ直下を使う。

```csharp
var provider = new GodotWindowsBuildProvider(godotExe, "Windows Desktop", productRoot, "game");
var source = new GitBuild(repository, "refs/heads/main", commitSha, scratchRoot, provider);
var host = new ExecutionHost(reservationDirectory, productRoot);
await host.RunAsync(source, new LocalProcessDevice(deviceId), new StartMode.Launch(),
    adapter, TimeSpan.FromMinutes(10), cancellationToken);
```

`productRoot` は checkout の外にある管理者指定の絶対パスだ。エクスポート成功後、`game.exe` と `.pck`・DLL などの付属ファイルをビルド単位のディレクトリにまとめて配置する。Windows のローカル実行ではその位置から起動する。ホストは起動前に EXE の SHA-256 を照合する。

ビルド済みゲームは、付属ファイルを含むディレクトリを同じルートに配置し、上の `source` を次の値に置き換える。ファイル名は実際のエクスポートに合わせる。この経路では Godot エディターも checkout も不要だ。

```csharp
var source = new ExistingProduct(new Product("release", "release/MyGame.exe", expectedExeSha256));
```

[QA #5](https://github.com/gua-project/gua-qa/issues/5) は Playtest の Windows export 契約を [QA #4 の共通実行基盤](https://github.com/gua-project/gua-qa/issues/4) に接続する。Windows x64・Godot 4.7 で、GDScript fixture の export、無効な preset の失敗処理、ソース削除後のヘッドレス起動と再利用を検証した。再現するには Windows で `GUA_TEST_GODOT` に Godot 実行ファイルの絶対パスを設定し、`dotnet test Gua.QA.slnx -c Release --filter FullyQualifiedName~GodotTests` を実行する。

## Unity・独自コマンド・CI 成果物

[QA #6](https://github.com/gua-project/gua-qa/issues/6) の各 Provider は、[#4 の共通実行基盤](https://github.com/gua-project/gua-qa/issues/4) に成果物ディレクトリと起動ファイルの SHA-256 を渡す。

| 入力 | ホスト側の指定 |
| --- | --- |
| Unity プロジェクト | `new UnityBuildProvider(editorPath, UnityPlayerTarget.Windows64, productRoot, "game")` を `GitBuild` に渡す。最後の引数は checkout 相対の Unity プロジェクトで、既定はルート。Editor に対象のビルドモジュールが必要。Windows64 と Linux64 のスタンドアロン Player に対応する。[Unity のビルド引数](https://docs.unity3d.com/6000.0/Documentation/Manual/EditorCommandLineArguments.html) |
| 独自コマンド | Runner の管理者が checkout の外にレジストリを用意する。`new LocalCommandRegistry(registryFile, productRoot).Select("desktop")` を `GitBuild` に渡す。ジョブ側で指定できるのは登録 ID。ホストは JSON の各引数をそのまま実行ファイルに渡す。コマンドは checkout を作業ディレクトリとして、環境変数 `GUA_BUILD_OUTPUT` が示すディレクトリへゲームと付属ファイルを出力する。 |
| CI で作成済みの ZIP | `new CiArtifactProvider(httpClient, archiveUri, archiveSha256, productRoot, entryPoint, commitSha)` を直接 `ExecutionHost.RunAsync` に渡す。ホストで設定した HTTPS URL から取得し、CI が記録した ZIP 全体の SHA-256 と一致した場合に展開する。`entryPoint` は ZIP 内の相対パス。コミット SHA は任意。認証が必要な場合は対象サービス用の HTTP クライアントを渡す。 |
| ローカルに展開済み | `ExistingProduct` に成果物ディレクトリ、起動ファイル、既知の起動ファイル SHA-256 を渡す。Unity Editor・独自コマンド・ダウンロードは不要。 |

独自コマンドのローカルレジストリ例。パスと引数は Runner にインストールしたツールに合わせる。

```json
{
  "desktop": {
    "executable": "C:\\BuildTools\\package-game.exe",
    "arguments": ["--configuration", "QA Desktop"],
    "entryPoint": "Game.exe"
  }
}
```

Windows で Unity の実ビルドを含めて再現するには、`GUA_TEST_UNITY` にライセンス認証済みの Unity Editor の絶対パスを設定し、`dotnet test Gua.QA.slnx -c Release` を実行する。実ビルド fixture は Unity 6000.5.3f1 の Windows64 を使用する。独自コマンドと CI ZIP のテストは Editor がなくても実行できる。

## Cloud からのジョブ実行

Runner ホストで `RunnerCloudClient` に接続先のプロジェクト、登録済み Runner ID、`RunnerPermissions.WorkJobs` を設定する。管理者が許可した成果物またはビルド手順、端末、起動モード、アダプターを `LocalJobProfile` に登録する。次は、用意したローカル設定を用いてジョブを待ち受ける例だ。

```csharp
using var cloud = new RunnerCloudClient(endpoint, runnerId, RunnerPermissions.WorkJobs, credentials);
var profile = new LocalJobProfile(endpoint.Project, "desktop", host, source, device,
    new StartMode.Launch(), TimeSpan.FromMinutes(10), adapter);
var worker = new CloudJobWorker(cloud, stateDirectory, [profile]);
await worker.ListenAsync(cancellationToken);
```

`PollAsync` は1回の取得、実行、完了通知を行う。手動ジョブには登録済みの成果物または固定コミットを使う。GitHub 自動ジョブを許可する場合は、リポジトリ・ref・ビルド Provider を指定した `GitBuild` を登録し、対象プロファイルだけ `AllowGitHubSource` を有効にする。割当ごとにリポジトリと ref を照合し、指定 SHA がその ref に属することを GitBuild が確認してからビルドする。端末、実行ファイル、引数を指令から設定する経路はない。

アダプターは `JobAttempt` の jobId・attemptId・runId と検証済み成果物を受け取り、終了コードを `JobResult` で返す。関連する Run を同じ Cloud プロジェクトと Runner に登録し、受領を確認したアダプターだけが `RegisteredRunId` にその runId を返す。Worker 自身が送信するのは対応プロファイル、リース更新、完了情報で、ゲーム本体はローカルに置く。

`stateDirectory` には再起動後も維持する Runner 専用の絶対パスを指定する。同じ登録には常に同じディレクトリを使う。Worker は初回起動前に割当と runId を記録し、完了通知前に結果を保存する。応答喪失後に同じ割当が届くと保存済み結果を再送する。起動済みで結果が残っていないジョブは `AlreadyClaimed` として二重起動を防ぐ。Cloud のキャンセル・再割当による 409、または更新できずローカルの20秒のリース予算が尽きた場合、Worker は実行をキャンセルし、端末解放を待つ。

[QA #8](https://github.com/gua-project/gua-qa/issues/8) は既存 Cloud API と [#7 のクライアント](https://github.com/gua-project/gua-qa/issues/7) を利用する。[Playtest #88](https://github.com/gua-project/gua-playtest/issues/88) の GitHub 割当照合を QA 側に集約し、[Playtest #85](https://github.com/gua-project/gua-playtest/issues/85) の端末予約・配置は [#4 の実行基盤](https://github.com/gua-project/gua-qa/issues/4) を使う。Playtest の参照切替と旧実装の整理は [Playtest #91](https://github.com/gua-project/gua-playtest/issues/91)、CLI・設定ファイルへの接続は [QA #9](https://github.com/gua-project/gua-qa/issues/9) で行う。

Phase 1 の先行 NuGet の対象、結合検証と公開手順は [Phase 1 の先行リリース](docs/phase1-release.md) を参照してください。
