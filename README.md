# Gua QA

Gua QA は、ゲームを起動してテストを実行し、その結果を記録する .NET ツールです。Gua はゲームの UI を操作・観測する機能を提供し、Gua QA は「どのビルドを、どの端末で、どのテストにかけるか」を管理します。Gua.Testing で書いた UI テストや、Gua.Testing.Visual によるスクリーンショット比較を実行できます。ローカルで完結でき、チームで結果を共有したいときは Gua Cloud に接続できます。[Gua 本体](https://github.com/gua-project/gua)

> **0.1.0-alpha.1 について**　このリリースは完全に未完成で、動作しません。

## 導入する

安定版の公開後は、お使いの OS に合わせて CLI をインストールできます。

| 環境 | インストールコマンド | 利用できる時期 |
| --- | --- | --- |
| Windows x64 | `winget install --id GuaProject.GuaQA --exact` | Microsoft の WinGet カタログへの掲載後 |
| macOS（Apple Silicon・Intel） | `brew install gua-project/tap/gua-qa` | [Gua の tap](https://github.com/gua-project/homebrew-tap) に安定版が反映された後 |

インストール後は `gua-qa --version` で確認できます。WinGet 版と Homebrew 版は .NET ランタイムを同梱しています。以下の UI テストをビルド・実行する場合は [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) もインストールしてください。

.NET SDK を使う環境では NuGet の .NET Tool としても導入できます。先行版を選ぶ場合は `--version <バージョン>` を指定します。

```sh
dotnet tool install --global Gua.QA.Cli
gua-qa --version
```

公開前に試す場合は、このリポジトリからローカル用のツールを作成できます。以下の例は PowerShell 7 を使います。

```powershell
git clone https://github.com/gua-project/gua-qa.git
cd gua-qa
dotnet pack src/Gua.QA.Cli -c Release -o ./artifacts/packages
dotnet tool install Gua.QA.Cli --source ./artifacts/packages --prerelease --tool-path ./artifacts/tools
$qa = (Get-Command ./artifacts/tools/gua-qa).Source
```

## 最初の UI テストを実行する

リポジトリ直下で次を実行します。WinGet・Homebrew またはグローバルな .NET Tool でインストールした場合は `$qa = 'gua-qa'` と設定してください。サンプルは .NET ホストを起動し、テスト内に作った UI のボタンを押して表示が変わることを確認します。ゲームの用意や Cloud アカウントは不要です。

```powershell
dotnet build examples/Gua.UiTests -c Release
$dll = './examples/Gua.UiTests/bin/Release/net10.0/Gua.UiTests.dll'
$config = ./examples/New-LocalProfile.ps1 -Directory ./artifacts/first-run -UiTestAssembly $dll
& $qa validate --config $config
& $qa run --config $config --profile desktop
```

成功すると終了コードは `0` になり、`result.json` の保存先が表示されます。同じフォルダーの `ui.trx` で各テストの合否と失敗理由を確認できます。2回目からは同じ設定で最後の `run` コマンドを実行してください。

自分のゲームを試すときは、生成された `gua-qa.json` の `productRoot` をゲームの配置先に、`source` のパスと SHA-256 を実際のビルドに、`test.assembly` を自分の UI テスト DLL に変更します。サンプルの `gameArguments` もゲームに合わせて変更してください。画面の見た目を検証する場合は、Visual アダプターと承認済みの基準画像を使います。[設定と実行例](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md)

## Gua Cloud と連携する

1. Gua Cloud の対象プロジェクトに Runner（テストを実行するマシン）を登録し、プロジェクト ID、Runner ID、登録資格情報を取得します。
2. Windows の Runner で、QA を実行するユーザーの資格情報ストアに登録資格情報を保存します。Gua Playtest CLI を用意し、PowerShell 7 で次を実行します。同じ接続先・プロジェクトで登録済みなら、この手順は省略できます。

   ```powershell
   $origin = 'https://cloud.example'
   $project = 'your-project-id'
   Read-Host 'Cloud が発行した登録資格情報' -MaskInput |
     gua-playtest cloud-auth store --origin $origin --project $project
   ```

3. `gua-qa.json` の最上位に次の `cloud` 設定を追加し、対象の UI または Visual プロファイルの `output` を `"cloud"` に変更します。接続先と ID は自分の環境の値に置き換えてください。

```json
"cloud": {
  "origin": "https://cloud.example",
  "project": "your-project-id",
  "runnerId": "your-runner-id"
}
```

同じ `run` コマンドを実行すると、ローカルにも結果を保存し、Cloud の会員画面の「外部 Runner の実行履歴」で合否を確認できます。Cloud からジョブを依頼する場合は、Runner 側で次のコマンドを起動してから、会員画面で Runner とプロファイルを選びます。

```powershell
& $qa listen --config $config
```

スクリーンショットを共有したい場合は、画像を確認してから個別に送信します。[画像の送信と基準画像の承認](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#cloud-でレビューした基準画像を取り込む)
