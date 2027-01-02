# gua-qa CLI

**English** | [日本語](cli.ja.md) · [README](../README.md)

[Local sample](#try-it-locally) · [Profiles](#profiles) · [UI](#run-guatesting-ui-tests) · [Artifacts](#upload-reviewed-artifacts) · [Visual](#manage-visual-baselines-locally)

`gua-qa` is a .NET 10 tool. In a configured run, it selects a profile from the runner administrator's `gua-qa.json`, retrieves or builds the game, reserves a device, launches the game, runs tests and saves results. The CLI includes the [v1 configuration schema](schemas/gua-qa-v1.schema.json).

## cloud-auth register (Windows)

```text
gua-qa cloud-auth register --origin <https-origin> --project <project-id> --name <display-name>
```

Request registration for the current Windows user. Leave the command running. An organization administrator must match the first `registrationId` printed by the CLI against the Cloud confirmation page and approve it within 10 minutes.

| Standard output (one JSON object per line) | Meaning |
| --- | --- |
| `{"registrationId":"…"}` | Awaiting approval. Registration is still pending. |
| `{"runnerId":"…"}` | The credential is in Windows Credential Manager. Check for exit code 0 and use this ID with `cloud enable --runner-id`. |

The command keeps the credential hidden and stops if QA or Playtest already saved one for this origin and project. It exits with 3 on failure or 4 on timeout or cancellation. Check the registration status in Cloud before trying again.

Registration leaves the runner stopped and creates no scheduled task. For agent-assisted setup, see the [Windows runner guide](agents/runner-setup-windows.md).

## Try it locally

With the .NET 10 SDK and [CLI](../README.md#install-the-cli) installed, run this from the repository root. You can skip configuration and Cloud sign-up.

```sh
gua-qa run --ui-project ./examples/Gua.UiTests
```

The CLI builds the project, runs the UI tests and prints the path to `result.json`. Open `ui.trx` in the same directory for individual results.

## Profiles

### Create profiles for your game (development build)

In a trusted working directory, have the built game executable ready and run these commands.

```sh
gua-qa init
gua-qa run
```

In a terminal, `init` asks for your game, test type, any adapter or test DLL and the profile name. For Visual, enter one baseline name for a single screen or a comma-separated list such as `title,settings-open,pause-menu` for an ordered scenario. Leave it blank if your adapter manages comparisons.

`init` sets the executable's parent as `productRoot`, calculates SHA-256 and generates a device GUID. Use `--device-id <GUID>` for an existing device. It creates `gua-qa.json` in the working directory. Results go under `artifacts/gua-qa` beside that file. Initialization refuses an existing file and additions refuse duplicate names.

### Everyday commands (development build)

This example checks the game's exit code with `smoke`, then makes a Visual profile called `desktop` the default. Adjust the paths, baseline name, environment and dimensions to match your game and adapter.

```sh
gua-qa init ./build/Game.exe
gua-qa run
gua-qa profile add desktop visual --adapter ./tools/Visual.exe --baseline title --environment windows-gl --width 1280 --height 720
gua-qa profile default desktop
gua-qa validate
gua-qa run
gua-qa status
```

| Task | Short form | Explicit form |
| --- | --- | --- |
| Initialize with a game | `gua-qa init ./Game.exe` | `gua-qa init --game ./Game.exe` |
| Add a profile | `gua-qa profile add desktop visual` | `gua-qa profile add --name desktop --type visual` |
| Run a profile | `gua-qa run desktop` | `gua-qa run --config ./gua-qa.json --profile desktop` |
| Validate | `gua-qa validate` | `gua-qa validate --config ./gua-qa.json` |
| Run a UI test project | `gua-qa run ./tests` | `gua-qa run --ui-project ./tests` |
| Enable output to a configured Cloud project | `gua-qa cloud enable desktop` | `gua-qa cloud enable --profile desktop` |

- `run` selects an explicit ID first, then `defaultProfile`, then the only profile. Use `gua-qa profile default --clear` to remove the default. If multiple choices remain, select one in a terminal. Ambiguous selections in CI or with redirected input exit with code 2.
- `run tests` selects a profile. Write `./tests` for a UI project directory or specify a `.csproj` file. Direct project runs skip the configuration file.
- Use `--config <file>` for a different configuration when managing or running profiles. Automatic lookup checks only the working directory. Continue to specify the configuration explicitly for `listen` and artifact transfers.
- `profile add` inherits the source (including the pinned hash), device and game arguments and selects local output. Specify the source with `--from smoke` or use the same selection rules as `run`.
- To start with Visual, append comparison settings to `gua-qa init ./Game.exe --name desktop --type visual --adapter ./Visual.exe`. For UI use `--type ui --assembly ./tests/Game.Tests.dll` or `--type ui --adapter <executable>`. For Playtest use `--type playtest --adapter <executable>`. Repeat `--game-arg` during initialization and `--adapter-arg` for adapter arguments.

### Check status and refresh a build (development build)

`gua-qa status` shows the default profile, output modes, local file and hash checks, device reservations and the latest completed result. `Ready` means the local checks passed. The command does not launch a game or connect to Cloud. Without a configuration it still checks `artifacts/gua-qa` for recent results. To also check registered iOS runtime connections, use `gua-qa status --check-devices` on macOS. This uses Keychain for authentication.

After rebuilding, verify the build's origin and run `gua-qa profile refresh` or `gua-qa profile refresh desktop`. Review the old and new SHA-256 values and type `y` to update only the selected `existing` profile's hash. Other profiles sharing the executable and the `commitSha` field stay unchanged. In automation supply the reviewed new value with `--reviewed-sha256 <digest>`. A normal `run` never updates the hash.

### Manage the configuration file

The runner administrator manages the configuration locally. Store the file used by `listen` outside the game checkout in an administrator-controlled directory. It defines the tools, adapters and allowed roots. Keep secrets out of it.

Run `gua-qa validate --config ./gua-qa.json` to check the structure and combinations of settings. QA verifies files, hashes, credentials and devices at runtime. Use `gua-qa schema` to print the schema for the installed version.

- Set `schemaVersion` to the integer `1`. Use absolute paths for `productRoot` (approved product root) and `stateDirectory` (persistent runner state).
- Each key in `profiles` is a profile ID used by the CLI and Cloud. Specify `source`, `test` and a device. `timeoutSeconds` covers the build through test completion and defaults to 300.
- On desktop, set `deviceId` to a stable UUID and supply `gameArguments` as an array. For iOS, use [`ios`](#cloud-jobs-and-ios).

| source.provider | Additional settings |
| --- | --- |
| existing | Both `productPath` and `entryPoint` are relative to `productRoot`. Set `sha256` to the executable's SHA-256. `commitSha` is optional. |
| ci | Set `archive` to an HTTPS ZIP URL and `archiveSha256` to the digest of the entire ZIP. `entryPoint` is relative to the extraction directory. `commitSha` is optional. |
| godot | Supply `repository`, `trustedRef`, `commitSha`, an absolute `editor` path and a Godot export `preset`. |
| unity | Use the same Git fields, an absolute `editor` path and a `target` of `windows64` or `linux64`. For both engines, `projectDirectory` is relative to the checkout and defaults to its root. |
| custom | Use the same Git fields, an absolute path to a local `registryFile` and a `commandId`. |

This registry defines a custom command called `desktop`. The build tool writes the game to the directory specified by `GUA_BUILD_OUTPUT`.

```json
{
  "desktop": {
    "executable": "C:\\BuildTools\\package-game.exe",
    "arguments": ["--configuration", "QA Desktop"],
    "entryPoint": "Game.exe"
  }
}
```

For Git sources, `repository` accepts an absolute local repository path or a GitHub HTTPS URL. Use a full `refs/heads/` or `refs/tags/` ref for `trustedRef` and a fixed 40-character commit SHA for `commitSha`.

## Test types and output

A `test` object of `{"type":"process"}` waits for the desktop game to exit and records its exit code. For external `ui`, `visual` or `playtest` adapters, set `test.executable` to the absolute executable path and `test.arguments` to an array of test definitions and options. You can also [run a UI assembly directly](#run-guatesting-ui-tests) or [configure Visual comparisons](#manage-visual-baselines-locally).

The adapter runs in `stateDirectory/runs/<runId>/`. QA passes `GUA_QA_RUN_ID`, `GUA_QA_DEVICE_ID`, `GUA_QA_PROCESS_ID` (desktop), `GUA_QA_PRODUCT`, `GUA_QA_BUILD_SHA256`, `GUA_QA_COMMIT_SHA`, `GUA_QA_TRIGGER`, `GUA_QA_OUTPUT` (output directory) and `GUA_QA_OUTPUT_MODE`. Adapter exit codes range from 0 to 99. Zero means success. QA maps out-of-range values to 1.

- `output: "local"` is the default. When the test finishes, QA prints the path to `result.json`. It records the run ID, profile, test type, verified SHA-256, commit and test exit code.
- With `output: "cloud"`, UI and Visual tests generate a Run v2 submission from the local report. It includes UTC start and finish times, profile, device GUID, target OS, build SHA-256, known commit, outcome and exit code. Cloud jobs include job and attempt IDs. QA includes UI case summaries and Visual checkpoints when available. Visual runs without checkpoints also use v2.
- UI and Visual ignore adapter-provided `cloud-run.json`. TRX files, image bytes and local paths stay local. Review and share artifacts separately. Legacy adapters such as Playtest must supply an external-run v1 `cloud-run.json` of at most 16 KiB with matching run ID, trigger, commit SHA and exit code.
- Set `cloud.project` and `cloud.runnerId`. `cloud.origin` defaults to `https://cloud.gua-project.dev/`. For custom HTTPS origins, pass `--origin <origin>` to both `cloud enable` and `cloud-auth store`. Follow the [credential examples](../README.md#connect-to-gua-cloud) to store or update credentials in Windows Credential Manager or macOS Keychain. QA and Playtest share credentials for the same Windows user, origin and project. Run `listen` as the same user and keep the macOS keychain unlocked. Manual local runs can work without Cloud credentials or settings.

### Review artifacts before publishing a run

To include artifact IDs in a UI or Visual submission, run the profile manually with `output: "local"`. Review the files, then use the same `stateDirectory` and Cloud settings to upload the artifacts before the run. For [component images](#compare-buttons-and-menus-in-the-same-run), submit the run first and share each image by checkpoint and role.

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --kind image --reviewed-sha256 <digest>
gua-qa runs send --config ./gua-qa.json --run <runId>
```

The first submission includes up to 32 completed artifact IDs for this run, origin, project and runner. Pending or unreviewed files are excluded. With `output: "cloud"`, QA submits immediately. Uploading files later leaves the original run body unchanged.

If transmission fails, keep the run directory and `stateDirectory/run-outbox/`. Use `gua-qa runs retry --config ./gua-qa.json --run <runId>` to resend the original ID and body to the same destination without rerunning tests. This requires an outbox record. QA skips submitted runs and records transfer status in `transfer.json` independently of test results. For Cloud jobs, QA retries transient failures up to twice while the assignment is active. Cloud cannot accept a new submission against an expired assignment.

## Run Gua.Testing UI tests

To run a prebuilt VSTest-compatible assembly, install the .NET SDK on the runner. Set `test.type` to `ui`, `test.assembly` to the absolute DLL path and `output` to `local` or `cloud`. Keep test adapters and dependencies alongside the assembly as you would for VSTest.

If the test creates its own UI, pass a single-target `.csproj` or a directory containing exactly one such file to `--ui-project`. QA builds in Release mode and saves local results under `artifacts/gua-qa/runs/<runId>/` in the working directory. See the [local sample](#try-it-locally).

After launching the game, QA runs `dotnet vstest` with the run's environment variables. Your test must connect to the game's Gua context. A failed or aborted suite, zero executed tests or a missing TRX fails the run.

- `ui.trx` contains individual names and failure details. `envelope.json` records the outcome, relative TRX path, size and SHA-256.
- When available, `uiCases` in the envelope and Cloud submission includes totals for passed, failed and skipped tests plus the first 256 failures with available file names and line numbers. QA uses class and method names from TRX definitions or a placeholder when unknown. Arguments, absolute paths and full stack traces stay local.
- External UI adapters can declare one `ui-test-results` TRX in `artifacts.json` to get the same summary.

To enable Cloud output for an existing UI or Visual profile, run `gua-qa cloud enable --profile desktop --project <project> --runner-id <runnerId>`. Cloud profiles in a file share the connection, so subsequent profiles only need `gua-qa cloud enable --profile visual`. Use `--config` to override the default `gua-qa.json` in the working directory.

### Link UI failures to repository lines

`includeRepositoryPaths` defaults to `false`. Current Gua Cloud supports `repositoryRelativePath`. Add `"includeRepositoryPaths": true` alongside `allowGitHubSource` in the profile. When a GitHub automation job and its run have matching commits, open the failing line at that commit from **Analysis logs → UI**. Check compatibility before enabling this field on older Cloud deployments.

QA matches absolute paths in the TRX to regular files in the Git build commit. For GitHub automation, it uses the job's commit. A verified `uiCases.failures[].location` in `envelope.json` and Run v2 looks like this.

    { "file": "MenuTests.cs", "line": 42, "repositoryRelativePath": "tests/UI/MenuTests.cs" }

Paths start at the checkout root and use `/` separators. If QA cannot verify a path (for example, an assembly built elsewhere, a relative stack frame or an untracked file), it sends just the file name and line number when available. Otherwise it omits `location`. Later configuration changes leave existing submissions and retries unchanged.

## Cloud jobs and iOS

Run `gua-qa listen --config "$HOME/GuaQA/gua-qa.json"` with a config outside the checkout. Set `allowGitHubSource: true` only on Git profiles that accept GitHub source overrides. Manual jobs without an override use the configured SHA. Press Ctrl+C to stop. In **Analysis logs**, check **Runner history** for progress and **UI** or **Visual** for results.

For iOS on a macOS runner, replace `deviceId` with `"ios": { "name": "iphone", "bundleId": "com.example.game", "mode": "launch" }`. Use `launch` to install and start a signed app or `attach` to connect to an existing runtime. Devices share the configured `stateDirectory`. Supply `deviceId`, `endpoint`, `trustedIsolatedLan`, `expectedBuild` and `runtimeKeyReference` in the device file. Reference an existing macOS Keychain entry.

```sh
gua-qa device register --config gua-qa.json --name iphone --device runtime-device.json
gua-qa device update --config gua-qa.json --name iphone --device runtime-device.json
```

## CLI exit codes

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Game or test failure. Check `result.json` for the test exit code. |
| 2 | Invalid command, configuration or profile |
| 3 | Runtime error during retrieval, verification, launch, device access, reporting or Cloud communication |
| 4 | User cancellation or `cloud-auth register` approval timeout |
| 5 | Profile timeout |

## Analyze saved runs

In the development build, `gua-qa analyze --run <id> [--compare <id>]` reads saved UI and Visual PNGs or Playtest recordings without starting a game. It defaults to `artifacts/gua-qa`. For other locations, use the original `--config` or pass `--state-directory`. Install ffmpeg and ffprobe on PATH for recordings. The following commands only estimate usage and report missing material.

```sh
gua-qa analyze --config ./gua-qa.json --run <id>
gua-qa analyze --config ./gua-qa.json --run <id> --compare <baselineId> --fps 2
gua-qa analyze --config ./gua-qa.json --run <id> --events input,state,checkpoint --before-seconds 5 --after-seconds 60 --audio
```

**Adding `--allow-external-ai` sends selected images and sampled frames to OpenAI at your expense.** Audio requires a separate `--audio` opt-in. Provide `GUA_QA_OPENAI_API_KEY` only in the local process environment. Review the visible and audible content first. The default covers the full recording at one frame per second, plus the last sampled frame of each segment. Choose `--fps 1` through `--fps 10`. Only `--events` limits the scope to selected input, event, state change or checkpoint windows. Check `plan.estimate`, `selected`, `excluded`, `gaps` and `warnings` before proceeding.

Post-run analysis is off by default. Append `--analyze` and the desired analysis options to a local `run` command. The test exit code is preserved. Cloud jobs cannot enable paid analysis. The result in `stateDirectory/analysis/<analysisId>.json` keeps observed events, hypotheses, sound, both sides of a comparison and unexamined ranges separate from the verdict. Cloud import requires its own approval and an enabled receiver. See the [local analysis guide and approval example (Japanese)](local-analysis.md).

## Local reports

When tests finish, QA saves `result.json` and `envelope.json` under `stateDirectory/runs/<runId>/`. The envelope uses `schemaVersion` 1 and records the test type, profile, device ID, target OS, build SHA-256, UTC start and finish times, exit code and outcome. It includes `commitSha` when known and `jobId` and `attemptId` for Cloud assignments.

Adapters save UI trees, comparison images and Playtest traces under `GUA_QA_OUTPUT`. To reference files in the report, finish writing them, then create `artifacts.json` in that directory. Use `GUA_QA_RUN_ID` for `runId` and compute `bytes` and `sha256` from each file. This example describes an empty trace.

```json
[{"runId":"0123456789abcdef0123456789abcdef","kind":"trace","path":"playtest/trace.jsonl","bytes":0,"sha256":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"}]
```

Use paths relative to the output directory with `/` separators. QA verifies size and SHA-256 and rejects links, paths outside the directory and mismatches. Omitting the manifest leaves the adapter artifact list empty.

Check `transfer.json` for `LocalOnly` (saved locally), `Pending` (submission started), `Submitted` (accepted) or `Failed` (transfer failed). UI and Visual use Run v2. Artifacts stay on disk and transfer status changes preserve the recorded test outcome.

## Upload reviewed artifacts

Review the content and destination first. Use `runId`, artifact `kind` and `sha256` from `envelope.json`. Configure the registered origin, project and runner ID under `cloud`. The CLI prints the Cloud artifact ID on success.

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --kind report --reviewed-sha256 <sha256>
gua-qa artifacts retry --config ./gua-qa.json
```

- `report` accepts up to 4 KiB of UTF-8 result JSON with `runId`, `status`, `reason`, `origin` and `postProcessingComplete` in that order. Use Cloud enum values. Extra fields, whitespace, newlines and BOMs are rejected.
- `log` (Cloud schema 11+) accepts a JSON array of up to 1,024 entries and 64 KiB. Use entries such as `{"sequence":3,"level":"warn"}` with increasing positive sequence numbers and levels `trace`, `debug`, `info`, `warn` or `error`. QA rejects message text and extra fields.
- `video` accepts non-fragmented MP4 files up to 64 MiB. Review the video and audio, remove subtitles, metadata, visible credentials and private data, then supply the reviewed file's hash. QA checks the container structure.
- `image` (Cloud schema 10+) accepts actual, expected and diff images. Use non-interlaced 8-bit grayscale or RGB PNGs with optional alpha, up to 8 MiB and 16,777,216 pixels. Extra chunks such as text are rejected. Open each image to check for sensitive content before using `--kind image --reviewed-sha256 <digest>`. Project members can retrieve the private image using its artifact ID.
- `artifacts retry` resumes incomplete approved transfers to the same origin, project and runner. It rejects changed files and reuses the reservation after a lost response. Keep the original run directory and files until transfer completes.

QA stores transfer records in `stateDirectory/artifact-outbox/`. Attachment transfers are independent of the test outcome and run submission status. Original log messages remain local.

In a .NET adapter, create a shareable log as shown below. Add its relative path, size, SHA-256 and `kind: "log"` to `artifacts.json`. After review, upload it with `artifacts send --kind log` and the reviewed hash.

```csharp
using var logs = System.Text.Json.JsonDocument.Parse(context.GetLogsJson());
var bytes = Gua.Cloud.Client.ShareableLog.FromGuaLogs(logs.RootElement);
await File.WriteAllBytesAsync(Path.Combine(outputDirectory, "shareable-log.json"), bytes);
```

## Share selected Playtest recordings and histories

### Import a saved Run

The development CLI imports an existing Playtest Run without starting the game. Use the directory named after the Run ID. For a recording, pass the approved export and its complete `PlaytestVideoPrepared` response. For a four-document Run, omit `--prepared` or supply a `PlaytestProgressPrepared` response to include selected checkpoints.

~~~sh
gua-qa playtest import --config ./gua-qa.json --profile choice --from ./qa-export/<runId> --os Windows --prepared ./qa-export/prepared.json
gua-qa playtest preview --config ./gua-qa.json --run <runId> --connection ready --progress --recording --actions --states > ./review/approval.json
~~~

Import is local. Preview requires a Cloud profile and defaults to a summary. Choose `--progress` independently of video. With `declarePlaytestRecording` enabled, `--recording` includes the video and timeline. Select actions and Game State separately. Inspect the destination, summary and selected files. Only after approval and a secrets review, set both top-level flags `approvedForSharing` and `reviewedForSecrets` to true in the Runner-controlled file outside `stateDirectory/runs`.

~~~sh
gua-qa playtest send --config ./gua-qa.json --run <runId> --approval ./review/approval.json
gua-qa playtest retry --config ./gua-qa.json --run <runId> --approval ./review/approval.json
~~~

Use `retry` after an interrupted transfer with the unchanged file. Remove the file to stop subsequent uploads. See the [walkthrough and local Cloud verification (Japanese)](playtest-cloud.md).

### Run a QA adapter

For `test.type: "playtest"` with the [four-document manifest](reporting.md), QA keeps the original Playtest `result.json`. Choose `output: "local"` for offline storage or `"cloud"` to submit only the v1 summary from `cloud-run.json`. Retry an interrupted submission with `gua-qa runs retry --config ./gua-qa.json --run <runId>`.

Recording and sharing require separate consent. With approval to declare the video SHA-256 to a [recording-capable receiver](review-contract.md), set the profile’s `declarePlaytestRecording` to `true` before running. It defaults to `false`. The declaration cannot be added after registration. To send the recording, review each file and create a [Runner approval file](reporting.md#添付の共有許可). Use the same registration that submitted the summary. Run `send` once and use `retry` after interruption.

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --playtest-approval ./review/approval.json
gua-qa artifacts retry --config ./gua-qa.json --run <runId> --playtest-approval ./review/approval.json
```

Approve the video and timeline together. You may exclude actions or Game State individually. Remove the approval file or switch the profile to `local` to stop further transfers. Previously shared data requires separate deletion. The general `artifacts retry --config <file>` command skips these attachments.

## Manage Visual baselines locally

A `"type": "visual"` test can specify a `baseline`. QA selects the latest approval matching the screen `name`, `environment` (such as OS and renderer), pixel `width` and `height`. Add `sha256` to pin a particular approval.

```json
{
  "type": "visual",
  "executable": "/opt/qa/visual-adapter",
  "baseline": { "name": "title", "environment": "linux-vulkan", "width": 1280, "height": 720 }
}
```

### Review an image interactively (development build)

```sh
gua-qa run desktop
gua-qa baseline review desktop
gua-qa run desktop
```

With no baseline, the first run captures an image and exits with code 1. `baseline review` shows an actual image from the selected profile's latest completed Visual run. Omit `desktop` for a single eligible profile. Choose one checkpoint from the list for a scenario. To review a specific image use `gua-qa baseline review desktop --run <id> --checkpoint settings-open`.

The CLI opens a temporary local HTML preview in your browser. Click the image to inspect it at full size. Enter the six-digit code in the terminal only if you approve the image. Press Enter alone to cancel. Use `--no-open` to print the preview path and open it yourself. QA checks the digest and dimensions and rejects changes to the image or configuration during review. Approval stays local and sends nothing to Cloud. An existing `sha256` pin still takes precedence.

Single-screen adapters must register `actual.png` and a `comparison.json` identifying the name and environment. In CI use the explicit approval procedure below.

### Approve with a reviewed digest

1. Prepare a profile and run `gua-qa run --config ./gua-qa.json --profile desktop`. If the baseline is missing, QA still starts the adapter to capture the image and marks the run as failed.
2. Open `actual.png` and check the screen and dimensions. Use the commands below with the reviewed file's path. QA checks the supplied digest and PNG header dimensions.
3. Run the profile again. QA stores approved versions under `stateDirectory/baselines/` and copies the selected image into each run. The `approved-baseline` artifact records its SHA-256.

```powershell
$png = './actual.png'
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $png).Hash
gua-qa baseline approve --config ./gua-qa.json --profile desktop --png $png --reviewed-sha256 $sha
```

Pass `GUA_QA_BASELINE_DIRECTORY` as `ScreenshotOptions.BaselineDirectory`, `GUA_QA_BASELINE_VARIANT` as `BaselineVariant` and `GUA_QA_BASELINE_NAME` as the comparison name to `GuaVisualAssertions.ExpectScreenshotAsync`. Keep `UpdateBaselines` at its default of `false` during comparisons.

### Compare multiple screens in one game session

#### Create a profile for your own game

Prepare a desktop game build and a Visual adapter that navigates the game, waits for each screen and captures it. You can skip `New-Profile.ps1` for your own game.

In the development build, use these commands to compare three screens. Adjust the paths and capture settings to your game.

```sh
gua-qa init C:/Games/MyGame/MyGame.exe --name desktop --type visual --adapter C:/Tools/MyVisualAdapter.exe --environment windows-gl --width 640 --height 360 --checkpoints title,settings-open,pause-menu
gua-qa run desktop
```

After the first run, use `gua-qa baseline review desktop` to review each image individually, then rerun the profile.

For manual setup, save this example as `gua-qa.json`. If you already have a configuration, add the `desktop` entry under `profiles` and adjust its paths relative to your existing `productRoot`.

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

1. Set the directories and fixed device UUID as described in [Profiles](#profiles). Both `productPath` and `entryPoint` are relative to `productRoot`. Replace the dummy `sha256` with the actual SHA-256 of the game executable.
2. Set `test.executable` to the absolute path of your adapter. Match the environment, resolution and ordered checkpoint IDs in `test.scenario` to the captures. IDs must be unique within the scenario. Add `sha256` to an individual checkpoint to pin its baseline. Choose either `test.scenario` or the single-screen `test.baseline` per profile.
3. Validate the configuration and run it using the key from `profiles` as `--profile`.

```sh
gua-qa validate --config ./gua-qa.json
gua-qa run --config ./gua-qa.json --profile desktop
```

For each `baseline_missing` entry in `visualCheckpoints` in `envelope.json`, review its `actual.png`. Substitute the run ID, checkpoint ID and reviewed image hash below, approve each image and rerun.

```sh
gua-qa baseline approve --config ./gua-qa.json --profile desktop --run <runId> --checkpoint settings-open --reviewed-sha256 <sha256>
```

#### Adapter contract and Cloud output

`GUA_QA_VISUAL_PLAN` points to an absolute JSON file path. Each array entry contains `id`, comparison `name`, `variant` and baseline `sha256` (null if missing). Use the shared `GUA_QA_BASELINE_DIRECTORY`. Write each comparison JSON and images under `visual/check-<id>/` and declare them in `artifacts.json` as `comparison` and `image` respectively. Register failure details as `unreachable.txt` or `capture_failed.txt` directly under that checkpoint directory. Continue after missing baselines, pixel differences or dimension mismatches. Stop after navigation or capture failures.

Cloud output includes `visualCheckpoints` in Run v2. Images stay local until reviewed. To upload and associate one with a submitted run, specify its checkpoint, role (`actual`, `expected` or `diff`) and reviewed SHA-256. The `expected` hash must match the baseline used.

```powershell
gua-qa artifacts send --config ./gua-qa.json --run <runId> --checkpoint settings-open --role actual --reviewed-sha256 <sha256>
gua-qa artifacts retry --config ./gua-qa.json
```

Use `retry` only after interruption. Sharing an image, commenting on it and approving a baseline are separate actions.

#### Set up and run the SettingsVisual sample only

Follow these steps from the repository root only to try the sample. `New-Profile.ps1` copies the sample game and add-on into a fresh directory, imports the game with Godot and generates `gua-qa.json` with a `desktop` profile. `$config` holds the generated file path.

[SettingsVisual](../examples/SettingsVisual/Program.cs) compares the title, settings and pause screens using one game process and connection. The adapter handles input and waits. For example, it waits for the settings fade to finish and the heading to appear. Each capture uses a frame newer than the one at arrival.

Install the .NET 10 SDK, PowerShell 7, Godot 4.7 with desktop rendering and the [Gua 1.5.0 Godot add-on](https://github.com/gua-project/gua/releases/tag/gua-v1.5.0). Extract `gua-godot-addon-v1.5.0.zip` and adjust the paths below. On Windows use the main Godot executable because `_console.exe` launches a separate process.

```powershell
dotnet build Gua.QA.slnx -c Release
$config = ./examples/SettingsVisual/New-Profile.ps1 -Directory ./settings-demo -Godot C:/Godot/Godot_v4.7-stable_win64.exe -GuaAddon C:/Gua/addons/gua
gua-qa run --config $config --profile desktop
```

The first run exits with 1. Open `envelope.json` next to the printed `result.json` path. Check that all three ordered `visualCheckpoints` report `baseline_missing`. In a development build, run `gua-qa baseline review --config $config` three times to approve the screens individually. For explicit digest approval, follow the steps below.

```powershell
$run = Get-Content -Raw '<path-to-envelope.json>' | ConvertFrom-Json
$run.visualCheckpoints | Select-Object id,status,reason,differentPixels
# Open each checkpoint's actual.png listed in its artifacts.
# Repeat the next two lines for each reviewed path and matching ID.
$sha = (Get-FileHash -Algorithm SHA256 -LiteralPath '<path-to-reviewed-actual.png>').Hash
gua-qa baseline approve --config $config --profile desktop --run $run.runId --checkpoint settings-open --reviewed-sha256 $sha
gua-qa run --config $config --profile desktop
```

After all three approvals, the same environment should pass. Append `"--changed"` to `gameArguments` and rerun. Only settings should differ. The sequence `matched / pixel_difference / matched` fails the run. Each checkpoint references its images and baseline SHA-256 when available. Failure to reach a screen gives `unreachable`, a capture error gives `capture_failed`, and remaining checkpoints are `not_run`.

Run the integration test with `python scripts/test-settings-visual.py --godot <godot-executable> --addon <addons/gua>`. If port 18765 is busy, use `--port` for the test or `-Port` when generating the profile.

### Compare buttons and menus in the same run

For the SettingsVisual sample, build the CLI from this branch. Add `-Components` to the `New-Profile.ps1` command above and use a fresh directory. This inserts the following checkpoints between `settings-open` and `pause-menu`, for a total of six comparisons.

```json
[
  {"id":"menu","target":{"id":"settings-menu","state":"open","width":480,"height":240}},
  {"id":"start","target":{"id":"start-game","state":"normal","width":160,"height":40}},
  {"id":"confirm","target":{"id":"confirm","state":"disabled","width":160,"height":40}}
]
```

`scenario.width/height` describe the full screenshot. `target.width/height` are the expected crop dimensions in physical pixels. Supply `scenario.viewport` when UI coordinates differ from screenshot pixels. For a 640×360 UI rendered at 2× within a 1320×740 frame, use `{"logicalWidth":640,"logicalHeight":360,"x":20,"y":10,"width":1280,"height":720}` and set the dimensions of a 160×40 button to 320×80.

The [sample adapter](../examples/SettingsVisual/ComponentCapture.cs) checks visibility, state and stable bounds, then crops a rendered screenshot in memory. Overlays within the rectangle remain visible. Failed component captures never fall back to saving the full screen. Check `visualCheckpoints[]` in `envelope.json` for `component.crop` or `component.failure` and the available `images.actual/expected/diff` references. Scenarios without `target` keep the previous format.

For runs with components, open `visual-review.html` next to `result.json` in a browser. Compare full screens and crops offline. Select an image to open the original PNG, or expand **SHA-256** below it to inspect its digest. Use `baseline approve --checkpoint <id>` to approve a local baseline.

Before sharing, check that your [Cloud receiver accepts QA component metadata](review-contract.md#run-v2-の追加情報). For `output: "local"`, submit the run with the first command. Run the second only after reviewing the Confirm button's actual image and its digest.

```powershell
gua-qa runs send --config ./gua-qa.json --run <runId>
gua-qa artifacts send --config ./gua-qa.json --run <runId> --checkpoint confirm --role actual --reviewed-sha256 <sha256>
```

Share `expected` and `diff` independently if needed. In **Analysis logs → Review**, select a shared image and drag over the area to comment on. Baseline approval is a separate action in **Visual**.

Run `python scripts/test-settings-visual.py --godot <godot-executable> --addon <addons/gua> --components` to check moving backgrounds, text overflow, state mismatches and unstable rendering.

### Import a baseline reviewed in Cloud

1. Inspect `actual.png`. Use `artifacts send --checkpoint` for a submitted run with checkpoints. For a single screen, you can [upload the image before publishing the local run](#review-artifacts-before-publishing-a-run).
2. As an admin or developer, open the run in **Analysis logs → Visual**. Select **Review and approve this image as a baseline** on the actual image. Check the image, dimensions, source commit and baseline branch. For components, Cloud locks the name (`component.baselineName`) and environment to the submitted values. For full screens, enter the profile's baseline name (checkpoint ID for scenarios) and environment.
3. Select **Download current approval record** to save the QA record as `approval.json`. Save the image as `baseline.png`. On a runner configured for the same Cloud project, run the following commands. For scenarios, append `--checkpoint <id>` to `baseline import`.

```powershell
gua-qa baseline import --config ./gua-qa.json --profile desktop --png ./baseline.png --approval ./approval.json
gua-qa run --config ./gua-qa.json --profile desktop
```

Verify the source of the approval record yourself. QA checks the project, branch, name, environment and dimensions against the configuration, then verifies the PNG dimensions and SHA-256 before caching it. Comparisons can run offline after import. Import a new approval when replacing the baseline in Cloud. A configured `sha256` pin takes precedence for manual runs.

### Use the pull request target branch for Visual baselines

Cloud specifies the target branch for PR jobs. A PR into `main` uses approvals for `main`, while a PR into `release/1.x` uses approvals for `release/1.x`. QA builds `source.ref` and `source.commitSha` as supplied. It takes the baseline branch and source commit from the assignment and approval data.

For a manual comparison, set `test.scenario` as follows.

```json
{
  "environment": "windows-gl",
  "width": 640,
  "height": 360,
  "baselineBranch": "main",
  "checkpoints": [{ "id": "settings-open" }]
}
```

Use `"baselineBranch": "release/1.x"` for a release profile. Single-screen `test.baseline` supports the same field. Omit it to keep using the unscoped local cache and approval commands. Manual runs prefer locally approved or imported versions for the specified branch. Use `sha256` to pin a version. If the branch-specific version is missing locally and Cloud is configured, QA requests the approval record and PNG.

QA still captures screens when a baseline is missing. Check the branch and `baselineFailure` under `visualCheckpoints[]` in `envelope.json`.

| baselineFailure | Action |
| --- | --- |
| `unapproved` | No eligible approval for this branch, screen, environment and resolution. Review `actual.png`, approve it for the target branch and start a new job. |
| `fetch_failed` | Check the connection, credentials and availability of the pinned version. |
| `verification_failed` | Check the approval record and image against the branch, artifact ID, source commit, dimensions and digest. |

QA never falls back to another branch or an unscoped image. When available, it records `baselineSha256`, `baselineBranch` and the approval's `baselineSourceCommitSha`. A directly approved local PNG has no known source commit. QA submits the verdict and metadata while keeping actual images and local paths private by default.

#### How runners retrieve pinned versions

Gua Cloud supports [branch-specific approvals and pinned retrieval](https://github.com/gua-project/gua-cloud/blob/main/docs/artifacts.md).

* Cloud fixes `baselineBranch` and `baselines` at the first PR job claim. Entries contain `name, environment, width, height, artifact, sha256, sourceCommitSha`. Only approvals with a verifiable 40-character source commit qualify. Missing screens count as unapproved. Retries use the same list.
* The runner uses a `baselines:read` token for `GET /api/v1/projects/{project}/runner/baselines/{name}/{environment}/{width}/{height}`. Pass URL-encoded `baselineBranch` and, for a pinned assignment, `artifact` and `sha256`. A manual request can specify just the digest alongside the branch.
* The approval JSON includes `baselineBranch` and `sourceCommitSha`. To fetch the image, send the same GET with the approval's artifact ID and digest plus `format=png`. A 404 for a pinned version stops retrieval without switching to the current approval.
* QA sends `reason` and available `baselineBranch`, `baselineSha256` and `baselineSourceCommit` in Run v2 `visualCheckpoints[]`. The local `baselineSourceCommitSha` becomes `baselineSourceCommit` on submission. Look up `baselineFailure` in the local `envelope.json`.
