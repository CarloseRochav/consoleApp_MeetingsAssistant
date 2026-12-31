# Installing Meeting Assistant 1.0.8.0

Owner's checklist for putting the desktop release on each machine. It is
built and published (2026-12-30), so there's nothing to build here. Version 1.0.4.0 can't
be installed: it has the old API address, and its link is dead because the old
storage account is disabled.

The install command contains a read-only SAS link. **It lives only in
`artifacts\release\1.0.8.0\install-command.txt` (git-ignored): never paste it
into this file or any other tracked file.**

## What you need

- Your DevLog username and password. The app asks once per machine; the
  password isn't stored.
- The vault folder where the `.md` reports should go on that machine.
- Administrator approval once, the first time a machine trusts the
  self-signed certificate.
- No provider key and no connection string: since step B the app has none.

## 0. Publish again (only if needed, on the dev PC)

Already done for 1.0.8.0 on 2026-12-30. Needed only for a new version, or if the
link stops working.

Machines on 1.0.5.0, 1.0.6.0 or 1.0.7.0 installed with its published command use the same link, so
they should update on their own (not seen happening yet).

The harness's own `appsettings.json` still names the storage of the previous Azure account.
The commands use the new account, where the API and frontend run. The
environment variable below overrides it for this PowerShell window only, and the
key is never printed. Run it from the repo root:

```powershell
$env:AzureStorage__ConnectionString = az storage account show-connection-string `
  --name stdlufg4cy7mlatesowner --resource-group rg-devlog-owner `
  --subscription paid-subscription-llms-usage --query connectionString --output tsv
dotnet run --project src\MeetingAssistant.Harness -- --publish-release artifacts\release\1.0.8.0 --apply
Remove-Item Env:AzureStorage__ConnectionString
```

This uses the private `releases` container and writes
`artifacts\release\1.0.8.0\install-command.txt`. It also prints the command, with
the link, on screen.

## A. A machine that already has the app (1.0.4.0 or older, or a local test build)

It can't update itself: it looks for updates at the disabled account. Run the
install command once (section B). Your data stays, and later updates should be automatic again (not tested yet across storage accounts).

## B. A new machine (or any machine with an older version)

1. Copy the contents of `artifacts\release\1.0.8.0\install-command.txt` from
   the dev PC to that machine. Use a private channel and don't save it in a
   shared place.
2. Open PowerShell as your normal user (not as administrator) and paste the
   command.
3. Approve the administrator prompt. It's only for trusting the certificate.
   If the machine already trusts it, there's no prompt.
4. The script ends with `Instalado: Meeting Assistant 1.0.8.0`.

On the **dev PC**, the script first removes the `dotnet run` development
registration, which has the same identity. Data in
`%LOCALAPPDATA%\MeetingAssistant` isn't touched.

## C. First run on each machine

1. **First-time setup** opens if the machine is missing its own values:
   pick the vault folder. The DevLog server address comes with the package.
2. **Sign in**: your DevLog username and password. The machine gets
   its own device token, encrypted for your Windows user.
3. The main window opens.

## D. Check that it works (about 2 minutes)

- [ ] The version is **1.0.8.0**. The app doesn't show it, so check in
      PowerShell:
      `(Get-AppxPackage -Name 962A0BC5-A1BC-432A-8A38-55011BFE3EE0).Version`
- [ ] Record about 30 seconds with some speech (button or hotkey), then stop.
- [ ] The `.md` shows up in the vault after about 1.5 to 2 minutes.
- [ ] History shows the new meeting, with its cost.
- [ ] Optional: **Delete** that test meeting from History (permanent; its `.md` stays).
- [ ] Videos lists and plays your videos; Prompts opens.
- [ ] On Record, pick a **Conversation type** other than Default, record again, and
      check that the report is of that type and the choice is still there after
      restarting the app.

## If something fails

| Symptom | Likely cause | What to do |
| --- | --- | --- |
| The install command fails with an authorization error | The SAS link expired or its access policy was replaced | Publish again (section 0): it prints a new command |
| "Meeting Assistant esta abierta" (`0x80073D02` up to 1.0.6.0) | The app is still running in the tray | Right-click its tray icon, **Exit**, and run the command again |
| "No se pudo confiar el certificado" | The administrator prompt was cancelled | Run the command again and approve the prompt |
| `0x800711C7` or the app blocked on start | Smart App Control | Machine-specific; not solved by the installer |
| Sign-in says the session was closed by the server | That machine's device was revoked | Sign in again: it gets a new device |
| Nothing connects, but the API is up | A setting or a `DevLog__BaseUrl` variable on that machine hides the packaged address | Settings shows the address in use; remove the override |
| No `.md` after several minutes | No network or the API is down | It waits and resends on its own; the recording is safe on disk |

## Record it

Once a machine is done, add one line to the 1.0.8.0 section of
`roadmap-meeting-ai-assistant.md`: the machine name, the date, and the job and
session ids of the test recording.
