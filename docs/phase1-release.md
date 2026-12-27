# Phase 1 の先行リリース

[QA #10](https://github.com/gua-project/gua-qa/issues/10) の対象は `0.1.0-alpha.1` のライブラリ7件と CLI ツール1件です。対象パッケージは[公開順リスト](../scripts/phase1-packages.txt)で管理しています。[Playtest #90](https://github.com/gua-project/gua-playtest/issues/90) は Execution 系、[#91](https://github.com/gua-project/gua-playtest/issues/91) は Cloud 系の参照を切り替えます。[#57](https://github.com/gua-project/gua-qa/issues/57) で [Reporting の2パッケージ](reporting.md) を追加し、現在の公開対象はライブラリ9件と CLI 1件です。

## パッケージを使った検証

```powershell
dotnet pack Gua.QA.slnx -c Release -o artifacts
./scripts/Test-Phase1Packages.ps1 -Packages artifacts -Version 0.1.0-alpha.1
```

テストは毎回、空のキャッシュと10件だけの一時フィードを作成します。Playtest 側を想定したコンソールプロジェクトがパッケージ参照で復元できること、推移依存を含む9件の ID と版、ローカルプロセスの起動・終了・端末予約の解放を確認します。同じフィードから CLI をインストールし、アダプターの失敗、タイムアウト後の解放、成果物ハッシュ不一致も検証します。Windows、macOS、Ubuntu の CI で実行します。

Playtest main（a004200e）の一時コピーでも CLI に4件の直接参照を追加し、推移依存を含む QA パッケージ7件を復元しました。各パッケージの SHA-512 がローカルで作成した nupkg と一致し、Release ビルドは警告・エラーともに0件でした。Playtest 側の呼び出し元の変更は #90・#91 で行います。

## Cloud と LAN の結合検証

- **既存 Cloud**。Windows で依存関係をインストール済みの gua-cloud checkout と OpenSSL を指定し、`node scripts/test-local-worker.mjs <cloud-checkout> <openssl>` を実行します。スクリプトは Wrangler の一時 Worker とローカル D1 に migration を適用し、一時会員・プロジェクト・Runner・手動 Job を作成します。QA Runner が HTTPS で登録を照合し、ジョブ取得、リース更新、実プロセス起動、Run 送信、完了通知を行います。最後に D1 の Attempt と Run が各1件で ID が一致することを検査します。TLS は一時的なループバック用証明書をテストクライアントで照合します。検証用登録情報・証明書のファイルは終了時に削除します。
- **別端末のランタイム**。下記の手順では2台目に Python 3.9 以上と `websockets==13.1` を用意し、SSH のホストエイリアスを指定します。テスト用 WebSocket サーバーは別端末のループバックにだけバインドし、SSH 転送を通して、配布パッケージの `RuntimeConnection` から認証とビルド照合を行います。正しい鍵とビルドで接続でき、誤った鍵またはビルドを拒否することを検証します。端末に送るのは一時ランタイム鍵です。

```powershell
dotnet restore tests/Phase1.Consumer --source ./artifacts --packages ./artifacts/lan-packages
dotnet build tests/Phase1.Consumer -c Release --no-restore
node scripts/test-lan-peer.mjs mac tests/Phase1.Consumer/bin/Release/net10.0/Phase1.Consumer.dll /path/to/venv/bin/python3
```

2026-12-04 に Windows の QA Runner と Gua Cloud Worker（7339b27e、一時 D1）で手動ジョブの完了と Run の関連付けを確認しました。別端末の試験は Windows と Mac の間で上記の SSH 転送とテスト用ランタイムを使用しました。本番 Cloud の運用環境と、iPhone 上の署名済みゲームの配置・起動は、この試験の検証範囲外です。運用環境での管理画面と端末を含む試験は [Cloud #16](https://github.com/gua-project/gua-cloud/issues/16)・[Cloud #18](https://github.com/gua-project/gua-cloud/issues/18) で追跡します。

## Cloud Analytics の UI・Visual 結合検証

両リポジトリをチェックアウトし、QA で `dotnet build Gua.QA.slnx -c Release`、Cloud で `bun install --frozen-lockfile` を実行します。QA から次のコマンドを実行すると、一時的なローカル D1・R2 に対して UI アセンブリの成功、Visual の差分による失敗、会員向け履歴と差分 PNG の対応を検証します。続いて実測画像を承認し、取り込み後の比較が一致することを確認します。

```powershell
node scripts/test-local-worker.mjs ../gua-cloud 'C:/Program Files/Git/usr/bin/openssl.exe' --analytics
```

会員画面の操作も検証する場合は、Cloud 側で `bun run build` を実行し、上記コマンドに `--browser` を加えます。ブラウザ試験は uv と Playwright を使います。Windows ではインストール済みの Edge を使い、別の Chromium を使う場合は `GUA_QA_BROWSER` に実行ファイルを指定します。

初回リリースの対象は UI と Visual です。Playtest の正式統合は #16 で扱います。

## nuget.org への公開

1. nuget.org のパッケージ所有者が Trusted Publishing に、owner `gua-project`、repository `gua-qa`、workflow `nuget-publish.yml`、environment `release` のポリシーを設定します。GitHub のリポジトリ変数または release 環境変数 `NUGET_USER` に、このポリシーに対応する nuget.org のプロフィール名を設定します。[NuGet の設定手順](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing)
2. 公開するコミットを main にマージし、そのコミットに `gua-qa-vX.Y.Z` 形式のタグを付けて push します。先行版には `gua-qa-v0.1.0-alpha.1` のように接尾辞を付けます。タグから接頭辞を除いた値が10件すべてのパッケージバージョンになります。

   ```sh
   git switch main
   git pull --ff-only
   git tag gua-qa-v0.1.0-alpha.1
   git push origin gua-qa-v0.1.0-alpha.1
   ```

3. ワークフローはタグのコミットを Windows・macOS・Ubuntu でビルドし、テストとパッケージからのインストールを検証します。すべて成功すると Ubuntu で作った対象10件を依存順に公開します。公開途中で停止した場合は、同じワークフローの失敗したジョブを再実行してください。すでに公開された版のマニフェストと内容が異なる場合は停止します。
4. 公開後の `verify-reporting` では NuGet.org から新規プロジェクトに復元して [利用例](../tests/Reporting.Consumer.cs) を実行します。[Playtest #92](https://github.com/gua-project/gua-playtest/issues/92) では 1.0.1 を採用しました。[復元・再送の検証結果](reporting.md#検証記録) を参照してください。

### iPhone 16 での追加確認（2026-12-04）

macOS の QA CLI とペアリング済みの iPhone 16 で、署名済みの Little Adventurer Guild を検証しました。USB で転送したループバック WebSocket と既存の Keychain 登録を使い、QA の端末登録、起動済みゲームへの `attach`、実際のビルド識別子の照合を確認しました。同じゲームに対する読み取り専用のシナリオでは、タイトル画面の `start.visible` が真になり、`Passed / GoalSatisfied` で終了しました。

QA の `launch` で署名済みアプリを再配置すると、ゲームが待ち受けを始めるまで一時的に接続を拒否することがありました。起動直後の WebSocket 接続を最大10秒の期限内で再試行する修正後、実機で再配置、起動、認証、ビルド照合、結果保存、所有プロセスの停止、予約解放を確認しました。この実機試験の通信経路は USB 転送です。Wi-Fi/WSS と本番 Cloud を経由する実機試験は別途確認が必要です。

## WinGet と Homebrew の配布

安定版タグを push すると、Windows x64 と macOS（arm64・x64）の自己完結型 CLI を各 OS でビルドし、起動を確認します。タグのテストと配布物の検証が通ると、GitHub Release に Windows の EXE、Mac 用アーカイブ、Homebrew formula、WinGet マニフェスト ZIP が掲載されます。先行版タグは NuGet のみを対象とします。

- **Homebrew** は [gua-project/homebrew-tap](https://github.com/gua-project/homebrew-tap) の同期ジョブが最新の安定版から formula を取得します。通常は6時間以内に確認します。すぐに反映するには tap の Actions で「Sync Gua QA」を実行してください。
- **WinGet** は [gua-project/winget-pkgs](https://github.com/gua-project/winget-pkgs) の版ごとのブランチから Microsoft に PR を提出します。自動提出には QA の `release` 環境に `WINGET_SUBMIT_TOKEN` を登録してください。指定 fork への書き込みと、そこから `microsoft/winget-pkgs` への PR 作成が可能なアカウントを使います。設定しない場合も Release とマニフェストは公開されます。手動提出は Python 3.11 以降と GitHub CLI を使い、同じ権限のアカウントで `gh auth login` した後、リポジトリ直下で `python scripts/submit-winget.py X.Y.Z` を実行してください。スクリプトは公開済み Release の SHA-256 を照合し、同じ版の提出を再実行した場合は既存 PR を表示します。WinGet からインストールできるのは Microsoft が採用した後です。
