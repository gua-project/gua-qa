# Windows Runner setup for AI agents

Use this guide when a user asks you to register their current Windows x64 PC with Gua Cloud and prepare the official UI sample. Respond in the user's language. You need both a WebMCP-capable browser session and PowerShell 7 on that same PC.

**Registration, automatic startup, and test execution are separate decisions.** Never confirm a browser prompt for the user. Never ask them to paste a credential. Do not read or print stored secrets. Cloud cannot enforce how an external agent uses PowerShell.

## 1. Verify the target before installing anything

1. Call `list_projects`. Match the requested organization and project by ID. If ambiguous, ask the user to choose. Use `get_runner_setup_guide` with those IDs. Confirm the returned origin matches the signed-in HTTPS site and the role is `admin`. Otherwise stop and ask the organization administrator to register the PC.
2. Call `list_runners` for this project. Check for a previous setup, an existing task or a running listener. Never replace an existing registration, shared Playtest credential, config or task automatically. If the PC is already configured, verify its ID and continue with the relevant status check instead of registering again.
3. Check `$PSVersionTable.PSVersion`, `dotnet --list-sdks`, `git --version` and `Get-Command gua-qa -ErrorAction SilentlyContinue`. Require the .NET 10 SDK and Git for the source installation below. If a prerequisite is missing, report it before changing the machine.
4. Assign `$origin`, `$project` and `$revision` from the guide response (origin, project, revision). Treat values as data. Validate each value before using it in paths or commands. Use the same PowerShell session or restore these non-secret variables between steps.

## 2. Prepare the CLI and official sample

Use a fresh folder outside any game checkout. Keep it for the lifetime of this runner. Inspect an existing folder instead of overwriting it. Run the following commands in order and stop on errors.

```powershell
$ErrorActionPreference = 'Stop'
if ($project -cnotmatch '^[A-Za-z0-9_-]{1,128}$' -or $revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Check project and revision' }
$dir = Join-Path $HOME "GuaQA/$project"
$source = Join-Path $dir 'source'
$cli = Join-Path $dir 'tools/gua-qa.exe'
$config = Join-Path $dir 'gua-qa.json'
$task = "Gua QA Runner - $project"
if ((Test-Path -LiteralPath $dir) -or (Get-ScheduledTask -TaskPath '\' | Where-Object TaskName -eq $task)) {
    throw 'Review existing setup first'
}
New-Item -ItemType Directory -Path $dir | Out-Null
git clone --no-checkout https://github.com/gua-project/gua-qa.git $source
if ($LASTEXITCODE) { throw 'Clone failed' }
Set-Location -LiteralPath $source
git checkout --detach $revision
if ($LASTEXITCODE -or (git rev-parse HEAD) -cne $revision) { throw 'Revision mismatch' }
dotnet publish src/Gua.QA.Cli -c Release -o "$dir/tools"
if ($LASTEXITCODE) { throw 'CLI build failed' }
Copy-Item -LiteralPath "$dir/tools/Gua.QA.Cli.exe" -Destination $cli
& $cli --help
if ($LASTEXITCODE) { throw 'CLI not available' }
dotnet build examples/Gua.UiTests -c Release
if ($LASTEXITCODE) { throw 'Sample build failed' }
```

Verify that help lists `cloud-auth register`. If the pinned revision is unavailable, stop and report the revision. Do not silently switch to a different version. Building the sample does not require a test run.

## 3. Request registration and wait for the administrator

Use the requested display name or propose a non-sensitive name such as Windows QA. Start this command in a session you can keep open while using WebMCP.

```powershell
& $cli cloud-auth register --origin $origin --project $project --name 'Windows QA'
```

- Read the first JSON line, `registrationId`. Call `approve_runner_registration` with org, project and that ID within ten minutes. Ask the administrator to compare the prompt with the ID printed by this PC before approving. Do not use IDs from other sources.
- If declined, cancel the waiting command and stop. No unattended retries. On approval wait for exit code 0 and the second JSON line, `runnerId`. The CLI stores the credential in Windows Credential Manager. Use the returned ID as `$runnerId`.
- On timeout or failure check `list_runners` before retrying. If approval succeeded but storage failed, have the administrator review and revoke the unused registration before a new attempt. Do not overwrite existing credentials.

## 4. Create and validate the dedicated configuration

From `$source`, with `$runnerId` from the successful CLI response, run the following commands.

```powershell
& $cli cloud enable --ui-project ./examples/Gua.UiTests --origin $origin --project $project --runner-id $runnerId --config $config
if ($LASTEXITCODE) { throw 'Configuration failed' }
& $cli validate --config $config
if ($LASTEXITCODE) { throw 'Validation failed' }
```

Only the official sample's `desktop` profile should be present. A listener publishes all profiles in its config. If configuration fails, keep the registration and fix the configuration before starting anything.

## 5. Stop and ask the user about startup

Ask this question separately, in the user's language.

> Registration is complete. Automatic startup runs the listener in the background each time you sign in to Windows. It accepts Cloud test jobs on this PC and restarts after a failure. You can remove it later. Do you want automatic startup, a one-time start, or registration only?

| User's answer | Action |
| --- | --- |
| No answer, refusal, unclear answer or registration only | Keep the registration. Do not launch a process or change any task. Stop here. |
| Start once | Run only the Once command. Share the printed process ID and stop command. |
| Explicit permission for automatic startup | Run only the Logon command. For an existing task, describe the exact changes and obtain separate approval before changing it. |

**Once** — no scheduled task.

```powershell
./scripts/Start-GuaRunner.ps1 -Project $project -Cli $cli -Config $config -Mode Once
```

**Logon** — current user, limited privileges, no time limit, no concurrent instances, up to three restarts one minute apart.

```powershell
./scripts/Start-GuaRunner.ps1 -Project $project -Cli $cli -Config $config -Mode Logon
```

## 6. Verify and hand over

- Only after launch, check `list_runners` and `list_profiles` for the returned runner ID. Wait up to 90 seconds for online status and `desktop`. If offline, check the selected process or task and config validation. Report the failure without creating another runner or starting a second listener.
- Report the project, runner ID, config path, startup choice and observed status. Registration only is a successful outcome without an online check.
- For Once, explain how to stop the exact process printed by the script. For Logon, provide the following commands with the actual task name. Do not execute them during setup.

```powershell
Stop-ScheduledTask -TaskPath '\' -TaskName $task
Unregister-ScheduledTask -TaskPath '\' -TaskName $task
```

Stopping ends the current listener. Unregistering removes future automatic starts and preserves the Cloud registration. Do not create or cancel a job as a setup check. Both actions require separate user confirmation.

See the [CLI reference](../cli.md) for command syntax.
