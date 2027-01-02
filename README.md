# Gua QA

**English** | [日本語](https://github.com/gua-project/gua-qa/blob/main/README.ja.md) · [CLI guide](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md) · [Reporting packages](https://github.com/gua-project/gua-qa/blob/main/docs/reporting.md) · [Contact us](https://gua-project.dev/contact/)

Gua QA launches games, runs tests and records results. [Gua](https://core.gua-project.dev/) lets tests interact with the game UI. Gua QA selects the build, device and tests for each run. Run Gua.Testing UI tests and Gua.Testing.Visual screenshot comparisons locally, or share results with your team through Gua Cloud.

The development build can [analyze images and recordings from saved runs](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#analyze-saved-runs) without restarting the game. `gua-qa analyze --run <id>` estimates usage offline. Sending media to OpenAI requires explicit consent and uses your own API account. No Gua Cloud subscription is required.

## Install the CLI

Check the [releases](https://github.com/gua-project/gua-qa/releases) for available builds. Package managers may take longer to list a release.

| Platform | Command | Availability |
| --- | --- | --- |
| Windows x64 | `winget install --id GuaProject.GuaQA --exact` | Once listed in the Microsoft WinGet catalog |
| macOS (Apple Silicon and Intel) | `brew install gua-project/tap/gua-qa` | Once the stable release reaches the [Gua tap](https://github.com/gua-project/homebrew-tap) |

Check the installation with `gua-qa --version`. WinGet and Homebrew builds include the .NET runtime. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build and run the UI sample below.

With the .NET 10 SDK you can also install the CLI as a .NET tool from NuGet. Add `--version <version>` to select a specific release.

```sh
dotnet tool install --global Gua.QA.Cli
gua-qa --version
```

To build a local tool from source, run these commands in PowerShell 7.

```powershell
git clone https://github.com/gua-project/gua-qa.git
cd gua-qa
dotnet pack src/Gua.QA.Cli -c Release -o ./artifacts/packages
dotnet tool install Gua.QA.Cli --source ./artifacts/packages --prerelease --tool-path ./artifacts/tools
$env:PATH = (Resolve-Path ./artifacts/tools).Path + [IO.Path]::PathSeparator + $env:PATH
```

## Run your first UI test

Install the .NET 10 SDK and CLI. If you haven't cloned the repository yet, run `git clone https://github.com/gua-project/gua-qa.git` followed by `cd gua-qa`. From the repository root, try the sample without a config file or Cloud account.

```sh
gua-qa run --ui-project ./examples/Gua.UiTests
```

The CLI builds the project in Release mode. The test creates its own UI, presses a button and checks that the display changes. Each run gets a directory under `artifacts/gua-qa/runs/<runId>/`. Open `ui.trx` next to the printed `result.json` path for individual results. Repeat the command to run the test again.

### Try your own game (development build)

In a trusted working directory, follow the prompts to select a built game and test type.

```sh
gua-qa init
gua-qa run
gua-qa status
```

The CLI saves settings in `gua-qa.json`. Next time, just run `gua-qa run`. With multiple profiles, select a default with a command such as `gua-qa profile default desktop`. See [profiles and examples](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#profiles).

**Keep `gua-qa.json` out of Git.** It contains runner-specific device IDs and absolute paths to test assemblies and working directories. Add it to your game's `.gitignore`. Share a `gua-qa.example.json` with placeholder paths and IDs instead.

## Connect to Gua Cloud

On Windows, [register a runner with administrator approval](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#cloud-auth-register-windows). This also stores the credential. Set `$project` to your project ID in PowerShell and skip to step 3. For manual registration, follow all three steps.

1. Register the machine that runs your tests as a runner in your [Gua Cloud](https://cloud.gua-project.dev/) project. Keep the project ID, runner ID and registration credential handy.
2. Store the credential as the user who will run QA. Skip this step if QA or Playtest already stored it for the same user, origin and project. On Windows, use PowerShell 7 to save it in Credential Manager.

   ```powershell
   $project = 'your-project-id'
   Read-Host 'Cloud registration credential' -MaskInput |
     gua-qa cloud-auth store --project $project
   ```

   On macOS, use zsh to save it in the runner user's Keychain. The prompt hides your input.

   ```zsh
   project='your-project-id'
   (IFS= read -rs 'credential?Cloud registration credential: ' && printf '%s\n' "$credential") |
     gua-qa cloud-auth store --project "$project"
   ```

3. Enable Cloud output for the sample. Replace `your-runner-id` with your runner ID. This creates `gua-qa.json` with a `desktop` profile.

   ```powershell
   gua-qa cloud enable --ui-project ./examples/Gua.UiTests --project $project --runner-id your-runner-id
   ```

   For an existing config, replace `--ui-project ./examples/Gua.UiTests` with `--profile desktop` or the name of your profile.

Run `gua-qa run --config ./gua-qa.json --profile desktop`. QA saves results locally. After submission, open your project's **Analysis logs** in Cloud. The **UI** tab shows test history and results. **Visual** shows screenshot comparisons.

To accept jobs from Cloud, have the runner administrator place the configuration outside the game checkout. This example uses the runner user's `GuaQA` directory. Start the listener, then select the runner and profile in Cloud.

```powershell
gua-qa listen --config "$HOME/GuaQA/gua-qa.json"
```

Screenshots stay local until you share them. To include images in a run, [review and upload them before publishing the run](https://github.com/gua-project/gua-qa/blob/main/docs/cli.md#review-artifacts-before-publishing-a-run).

Build from source to try [button and menu comparisons](docs/cli.md#compare-buttons-and-menus-in-the-same-run) and [importing and sharing saved Playtest runs](docs/cli.md#share-selected-playtest-recordings-and-histories). Results and checkpoints can be shared without video. Check [receiver compatibility](docs/review-contract.md) before enabling the new Cloud features.
