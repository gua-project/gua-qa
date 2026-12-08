# Gua QA

Gua QA は、ゲームを起動してテストを実行し、その結果を記録する .NET ツールです。[Gua](https://core.gua-project.dev/) はゲームの UI を操作・観測する機能を提供し、Gua QA は「どのビルドを、どの端末で、どのテストにかけるか」を管理します。Gua.Testing で書いた UI テストや、Gua.Testing.Visual によるスクリーンショット比較を実行できます。ローカルで完結でき、チームで結果を共有したいときは Gua Cloud に接続できます。

## 導入する

お使いの OS に合わせて CLI をインストールできます。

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

ビルドして試す場合は、このリポジトリからローカル用のツールを作成できます。以下の例は PowerShell 7 を使います。

```powershell
git clone https://github.com/gua-project/gua-qa.git
cd gua-qa
dotnet pack src/Gua.QA.Cli -c Release -o ./artifacts/packages
dotnet tool install Gua.QA.Cli --source ./artifacts/packages --prerelease --tool-path ./artifacts/tools
$env:PATH = (Resolve-Path ./artifacts/tools).Path + [IO.Path]::PathSeparator + $env:PATH
```

## 最初の UI テストを実行する

.NET 10 SDK と CLI を用意し、リポジトリ直下で次のコマンドを実行します。

```sh
gua-qa run --ui-project ./examples/Gua.UiTests
```

CLI がプロジェクトを Release ビルドし、テスト内に作った UI のボタンを押して表示が変わることを確認します。結果は実行ごとに `artifacts/gua-qa/runs/<runId>/` に保存されます。表示された `result.json` と同じフォルダーの `ui.trx` で各テストの合否を確認できます。再実行も同じコマンドです。

自分のゲームを起動する場合や Cloud に結果を送る場合は、ゲーム・端末・テストを指定した `gua-qa.json` を用意します。[設定と実行例](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md)

**`gua-qa.json` は Git にコミットしないでください。** テスト DLL や作業ディレクトリの絶対パス、端末 ID など、Runner ごとの情報を含みます。自分のゲームでも `.gitignore` に `gua-qa.json` を追加してください。チームで設定例を共有するときは、パスや ID をサンプル値に置き換えた `gua-qa.example.json` を使えます。

## Gua Cloud と連携する

1. [Gua Cloud](https://cloud.gua-project.dev/) の対象プロジェクトに Runner（テストを実行するマシン）を登録し、プロジェクト ID、Runner ID、登録資格情報を取得します。
2. QA を実行するユーザーで登録資格情報を保存します。Windows では資格情報マネージャーを使います。PowerShell 7 の例です。同じユーザー・接続先・プロジェクトで Playtest または QA から保存済みなら、この手順は省略できます。

   ```powershell
   $project = 'your-project-id'
   Read-Host 'Cloud が発行した登録資格情報' -MaskInput |
     gua-qa cloud-auth store --project $project
   ```

   macOS では Runner ユーザーのキーチェーンに保存します。次の例は zsh 用です。入力した資格情報は画面に表示されません。

   ```zsh
   project='your-project-id'
   (IFS= read -rs 'credential?Cloud が発行した登録資格情報: ' && printf '%s\n' "$credential") |
     gua-qa cloud-auth store --project "$project"
   ```

3. 最初の UI テストで使ったプロジェクトに Cloud 出力を設定します。以下のコマンドは `gua-qa.json` と `desktop` プロファイルを作成します。Runner ID を自分の値に置き換えてください。

   ```powershell
   gua-qa cloud enable --ui-project ./examples/Gua.UiTests --project $project --runner-id your-runner-id
   ```

   既存の設定を使う場合は `--ui-project ./examples/Gua.UiTests` の代わりに `--profile desktop` を指定してください。

`gua-qa run --config ./gua-qa.json --profile desktop` を実行すると、ローカルにも結果を保存し、Cloud の会員画面の「外部 Runner の実行履歴」で合否を確認できます。

Cloud からジョブを受ける常設 Runner では、管理者が設定をゲームのチェックアウト外に配置します。次は、Runner ユーザーの `GuaQA` ディレクトリに配置した設定で待ち受ける例です。起動後、Cloud の会員画面で Runner とプロファイルを選びます。

```powershell
gua-qa listen --config "$HOME/GuaQA/gua-qa.json"
```

スクリーンショットを共有したい場合は、画像を確認してから個別に送信します。[画像の送信と基準画像の承認](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#cloud-でレビューした基準画像を取り込む)
