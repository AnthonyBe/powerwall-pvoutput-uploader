# Tesla Powerwall → PVOutput Uploader

A Windows service that reads a **Tesla Powerwall** gateway and uploads live data to [pvoutput.org](https://pvoutput.org).
It's based on the Java [PVOutput Integration Service](https://bitbucket.org/pvoutput/pvoutput-integration-service), but only
supports the Powerwall.
It ships as one self-contained `PowerwallUploader.exe`, so you don't need Java or a .NET runtime.

<a href="https://www.buymeacoffee.com/AnthonyBe" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/default-orange.png" alt="Buy Me A Coffee" height="28" width="119"></a>

> **Before version 3.0.0, this was called PVOutput Integration Service (.NET)**, and its service was `PVOutputService`. See
> [Updating from PVOutputService](#updating-from-pvoutputservice-version-2) if that's the one you have.

It's a drop-in replacement for the Java build's `format=powerwall` setup:

- **Same uploads, byte for byte.** Checked against 4,218 statuses the Java service actually sent.
- **Same files.** It writes the same `PW0-yyyy-MM-dd.log` reading files and the same `status.log`, so your history carries over and you can roll back.
- **JSON config.** One `pvoutput.json` replaces `pvoutput.ini` + `powerwall.ini`, and there's a one-command converter.

## Contents

- [Install](#install)
  - [Using a different folder](#using-a-different-folder)
  - [New install](#new-install)
  - [Moving from the Java service](#moving-from-the-java-service)
  - [Removing the old Java service](#removing-the-old-java-service)
  - [What the installer locks](#what-the-installer-locks)
- [New versions](#new-versions)
- [Updating to a new version](#updating-to-a-new-version)
  - [Updating from PVOutputService (version 2)](#updating-from-pvoutputservice-version-2)
- [Configuration (`pvoutput.json`)](#configuration-pvoutputjson)
- [Commands](#commands)
- [Gateway certificate](#gateway-certificate)
- [Logs](#logs)
- [Scope](#scope)
- [Support](#support)
- [Building](#building)
  - [Releasing](#releasing)
- [Licence](#licence)

## Install

1. Download `PowerwallUploader-<version>-win-x64.zip` from [Releases](../../releases).
2. Open PowerShell **as administrator** and paste these lines one at a time. Change the first one to the file you
   downloaded.
   ```powershell
   $zip = "$HOME\Downloads\PowerwallUploader-vX.Y.Z-win-x64.zip"
   Unblock-File -LiteralPath $zip
   Expand-Archive -LiteralPath $zip -DestinationPath 'C:\Program Files\PowerwallUploader'
   cd 'C:\Program Files\PowerwallUploader'
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   ```
   Windows blocks downloaded files and scripts by default. `Unblock-File` clears that for this zip, and the last line
   allows scripts in this PowerShell window only.
3. In the same window, follow the steps for a new install, or for moving from the Java service.

**To check that the download is genuine** (optional, from version 3.1.0): GitHub signs a record that each zip was built from
this project's code. If you have the [GitHub CLI](https://cli.github.com), this checks it:

```powershell
gh attestation verify $zip --repo AnthonyBe/powerwall-pvoutput-uploader
```

`SHA256SUMS.txt`, beside the zip on the release page, only shows whether the download is complete. Compare it with
`Get-FileHash $zip`.

### Using a different folder

The program doesn't have to be in `C:\Program Files`. Use your own folder, such as `D:\Application\PowerwallUploader`,
wherever this guide says `C:\Program Files\PowerwallUploader`. Three things to know:

- **Give it a folder of its own**, on a drive in this PC that uses NTFS (almost every Windows drive does; many USB sticks
  don't). The service has full rights on the PC, so `install-service.ps1` locks that folder: only administrators can change
  it. It never changes the folder above it or your other programs, and it stops if it finds other things in the program's
  folder. Run it from the real folder, not through a link to it.
- The script may warn that other accounts could rename or replace things in the folder **above** it, or above your settings
  or logs. That's normal for a folder you made yourself, and only matters if you share the PC or are worried about malware.
  `C:\Program Files` doesn't have that gap.
- Until you run `install-service.ps1`, other accounts on the PC can change the files in your folder. If you share the PC,
  lock it yourself straight after unzipping, with your own folder in the first line:

  ```powershell
  $folder = 'D:\Application\PowerwallUploader'
  icacls $folder /setowner "*S-1-5-32-544" /T
  icacls $folder /reset /T
  icacls $folder /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX"
  ```

### New install

1. Create `pvoutput.json`, let only administrators and Windows itself read it, and open it in Notepad. Do this before you
   type a password into it:
   ```powershell
   Copy-Item .\pvoutput.sample.json .\pvoutput.json
   icacls .\pvoutput.json /inheritance:r /grant:r '*S-1-5-32-544:F' '*S-1-5-18:F'
   notepad .\pvoutput.json
   ```
   Set at least these, then save the file:
   - `PvOutput`: your `ApiKey` and `SystemId`, from PVOutput's **Settings** page
   - `TimeZone`: your time zone, for example `Australia/Sydney`
   - `Powerwall`: your gateway's address in the three URLs, and `LoginPassword`
   - `Powerwall.Direction`: `In` uploads what your home uses, and `Out` uploads what your solar generates
2. Show the certificate thumbprint of the gateway:
   ```powershell
   .\PowerwallUploader.exe pin-cert
   ```
   **Check that it's really your gateway before you go on**, because the next step sends it your password. `pin-cert`
   shows whatever answers at that address. Do this on your own home network, check the address in the Tesla app or your
   router, and compare the thumbprint with the one another device shows: open the gateway's address in Firefox there and
   look at the certificate's SHA-1 fingerprint (some other browsers only show SHA-256). Then paste it into `Powerwall.CertificateThumbprint`
   (see [Gateway certificate](#gateway-certificate)).
3. Check it, without uploading anything:
   ```powershell
   .\PowerwallUploader.exe test
   ```
4. Install and start the service:
   ```powershell
   .\install-service.ps1
   ```

### Moving from the Java service

1. Convert your existing config:
   ```powershell
   .\PowerwallUploader.exe import-ini "C:\Program Files (x86)\PVOutput\conf"
   ```
   This writes `pvoutput.json`, which only administrators can open because it holds your API key and gateway password.
   It also copies the Java `logs\status.log` into your log directory, so statuses that were already sent aren't uploaded again.
   It also connects to your gateway and **pins its certificate** (`Powerwall.CertificateThumbprint`), so the service
   trusts only your gateway. If the gateway isn't reachable at that moment, run `.\PowerwallUploader.exe pin-cert` later.
2. Check it, without uploading anything:
   ```powershell
   .\PowerwallUploader.exe test
   ```
3. Stop the Java service, copy its list of sent statuses again, and install the new service. Without the copy, everything
   the Java service sent since step 1 would be uploaded again. Statuses that end up in the list twice do no harm. The
   first two lines make this window use the same `PVOUTPUT_` variables as the service, if you've set any.
   ```powershell
   Get-ChildItem Env:PVOUTPUT_* | Remove-Item
   [Environment]::GetEnvironmentVariables('Machine').GetEnumerator() | Where-Object Key -like 'PVOUTPUT_*' | ForEach-Object { Set-Item "Env:$($_.Key)" $_.Value }
   Stop-Service PVOutputSvc
   $logs = (.\PowerwallUploader.exe validate | Select-String '^LogDirectory: (.+)$').Matches[0].Groups[1].Value
   $sent = 'C:\Program Files (x86)\PVOutput\logs\status.log'
   (Get-Content $sent) | Add-Content "$logs\status.log"
   ```
   If it can't find `status.log`, the Java service is probably installed somewhere else: correct the `$sent` line, then run
   the last two lines again. Only carry on without the file if the Java service has never sent anything.

   If there's no red error text, install the new service. `-StopJavaService` also disables the old `PVOutputSvc`:
   ```powershell
   .\install-service.ps1 -StopJavaService
   ```
   If either part fails, this puts the Java service back:
   ```powershell
   .\uninstall-service.ps1
   Set-Service PVOutputSvc -StartupType Automatic
   Start-Service PVOutputSvc
   ```
   The script checks the settings, installs an auto-start (delayed) service with restart-on-failure, and starts it. It also
   [locks the program, settings and logs](#what-the-installer-locks).

**To roll back:** the two services keep separate upload ledgers (`status.log`). Copy the .NET one back first,
otherwise the Java service will re-upload everything the .NET service already sent. In a new PowerShell window, opened as
administrator:

```powershell
cd 'C:\Program Files\PowerwallUploader'
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
Get-ChildItem Env:PVOUTPUT_* | Remove-Item
[Environment]::GetEnvironmentVariables('Machine').GetEnumerator() | Where-Object Key -like 'PVOUTPUT_*' | ForEach-Object { Set-Item "Env:$($_.Key)" $_.Value }
$logs = (.\PowerwallUploader.exe validate | Select-String '^LogDirectory: (.+)$').Matches[0].Groups[1].Value
```

If that shows an error, set it yourself, for example `$logs = 'C:\ProgramData\PowerwallUploader'`. Then run these. Leave
out the `Copy-Item` line in two cases:
- `$logs` is `C:\Program Files (x86)\PVOutput\logs`, because both services then share one list.
- The command above found `$logs`, and there's no `status.log` in that folder. PVOutput then hasn't accepted anything from
  the new service yet.

```powershell
.\uninstall-service.ps1
Copy-Item "$logs\status.log" 'C:\Program Files (x86)\PVOutput\logs\status.log' -Force
```

If there's no red error text, start the Java service again:

```powershell
Set-Service PVOutputSvc -StartupType Automatic; Start-Service PVOutputSvc
```

The `PW0-*.log` reading files are shared and use the same format, so no readings are lost.

Once you're happy with the new service, see [Removing the old Java service](#removing-the-old-java-service).

### Removing the old Java service

Once the new service has been uploading properly for a week or so, you can remove the Java one. Its `conf` folder still
holds a copy of your API key and gateway password, so it's worth doing. **Afterwards you can't
[roll back](#moving-from-the-java-service) without installing it again.**

Keep it if it also uploads anything other than your Powerwall, because this program doesn't replace that.

1. In PowerShell opened **as administrator**, check what's in use. Keep this window open for the other steps. The third and
   fourth lines make it use the same `PVOUTPUT_` variables as the service, if you've set any:
   ```powershell
   cd 'C:\Program Files\PowerwallUploader'
   Get-Service PowerwallUploader, PVOutputSvc
   Get-ChildItem Env:PVOUTPUT_* | Remove-Item
   [Environment]::GetEnvironmentVariables('Machine').GetEnumerator() | Where-Object Key -like 'PVOUTPUT_*' | ForEach-Object { Set-Item "Env:$($_.Key)" $_.Value }
   .\PowerwallUploader.exe validate
   (Get-CimInstance Win32_Service -Filter "Name='PVOutputSvc'").PathName
   ```
   Go on only if `PowerwallUploader` is `Running`, and `PVOutputSvc` is `Stopped` or can't be found. The last line shows
   where the Java service is installed: its folder is the one above `bin`, normally `C:\Program Files (x86)\PVOutput`.
2. **Check that nothing you still use is in the Java folder.** `validate` shows your settings file (`... is valid`) and your
   `LogDirectory`, which holds your history.
   - If the new program or its settings file is in the Java folder, stop here and keep the folder.
   - If `LogDirectory` is the Java folder, or is inside it, [move your logs](#moving-your-logs-out-of-the-java-folder) first.
3. See whether the Java folder has reading files that you want to keep, before anything is removed. Change the first line if
   it's somewhere else:
   ```powershell
   $java = 'C:\Program Files (x86)\PVOutput'
   Get-ChildItem -LiteralPath $java -Recurse -Filter 'PW*.log' | Select-Object FullName
   ```
   If you've just moved your logs, these are the originals, and you already have copies. Otherwise they're from before you
   moved to the new service. PVOutput already has what was uploaded from them, but copy them somewhere else if you want them.
4. Open **Settings > Apps > Installed apps** (**Apps & features** on Windows 10) and look for PVOutput Integration Service.
   If it's there, uninstall it. If it isn't, just go on.
5. Remove the service, if it's still there. If this says that the service doesn't exist, it's already gone:
   ```powershell
   sc.exe delete PVOutputSvc
   ```
6. Delete the Java folder. **This is permanent: it doesn't go to the Recycle Bin.** Check once more that `$java` isn't your
   `LogDirectory`, which can have a similar name, and that your `LogDirectory` isn't inside it.
   If this says that the folder doesn't exist, it's already gone:
   ```powershell
   Remove-Item -LiteralPath $java -Recurse
   ```
7. Check that the new service is still `Running`:
   ```powershell
   Get-Service PowerwallUploader
   ```
   If the installer ever warned that your log folder isn't locked because the Java service may use it, lock it now:
   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   .\install-service.ps1
   ```

#### Moving your logs out of the Java folder

You only need this if step 2 above sent you here. **If you've set a `PVOUTPUT_LogDirectory` system variable**, it overrides
the settings file, so deal with it first: put its value in the settings file as `LogDirectory`, with each `\` written twice,
delete the variable and restart the PC. Then start again from step 1 of
[Removing the old Java service](#removing-the-old-java-service).

In the same window:

1. Choose the folders. Change the first line to your `LogDirectory`, and the second to a new folder if you don't want that one.
   **The new folder must be outside the Java folder**, or it would be deleted with it:
   ```powershell
   $old = 'C:\Program Files (x86)\PVOutput\logs'
   $new = 'C:\ProgramData\PowerwallUploader'
   Test-Path -LiteralPath $new
   ```
   **Go on only if this says `False`.** `True` means that the second folder already exists: change it to one that doesn't, and
   run these again.

   Then stop the service, make the new folder so that only administrators can open it, and copy the logs and history to it.
   Paste these lines one at a time, and stop at the first one that shows an error:
   ```powershell
   Stop-Service PowerwallUploader
   New-Item -ItemType Directory -Path $new
   icacls $new /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F"
   Get-ChildItem -LiteralPath $old | Where-Object Name -match '^(status\.log|service-logs|.*-\d{4}-\d\d-\d\d\.log)$' | Copy-Item -Destination $new -Recurse
   Get-ChildItem -LiteralPath $new
   ```
   If a line shows an error, or the list doesn't include `status.log` and your reading files (such as
   `PW0-2026-12-24.log`, or with your own `Powerwall.LogFilePrefix`), run `Start-Service PowerwallUploader` and stop here.
   The service still uses the old folder. To try again, choose another new folder, because this one now exists.
2. Open the settings file that `validate` showed, normally this one:
   ```powershell
   notepad .\pvoutput.json
   ```
   Set `LogDirectory` to the new folder, with each `\` written twice: `"C:\\ProgramData\\PowerwallUploader"`. Save the file.
3. Check it:
   ```powershell
   .\PowerwallUploader.exe validate
   ```
   **Go on only if `LogDirectory:` shows the new folder.** If it doesn't, correct the settings file and check again.
4. Only if you've set the service to run as another account, give that account access to the new folder:
   ```powershell
   $account = 'YOUR-PC\account'
   icacls $new /grant "${account}:(OI)(CI)M"
   ```
5. Start the service with the new folder:
   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   .\install-service.ps1
   ```
   If this shows an error, fix what it says and run it again, because nothing is uploaded until the service is running. Don't
   change `LogDirectory` back to the old folder: the service may already have added to the history in the new one.
6. Do the check in step 4 of [Updating to a new version](#updating-to-a-new-version), then go back to step 3 above.

#### Removing Java itself

This is optional. This program doesn't use Java, but something else on the PC might, and Windows doesn't keep a list of what
does. Keep Java if you're not sure. These show most programs that are using it right now, and services set up to use it. They
can miss programs that only start Java when needed, or that load it inside themselves:

```powershell
Get-Process java, javaw -ErrorAction SilentlyContinue | Select-Object Name, Id, Path
Get-CimInstance Win32_Service | Where-Object PathName -match 'java|jre|jdk' | Select-Object Name, State, PathName
```

If nothing needs it, open **Settings > Apps > Installed apps** again, search for `Java`, and uninstall each version. Java from
other suppliers has other names, such as Eclipse Temurin. See also [Oracle's instructions](https://www.java.com/remove). If
another program then stops working, install Java again.

### What the installer locks

Every time it runs, `install-service.ps1` sets who can open the program's files:

| What | Administrators and Windows itself | Everyone else |
|---|---|---|
| The program folder, and the program's own files in it | full control | can open them, not change them |
| `pvoutput.json`, and any other settings or logs in the program folder | full control | nothing |
| `LogDirectory`, and everything in it | full control | nothing |

The log folder is locked because your energy use shows when people are home, and because the service uploads what's in it.
It's left as it is, with a warning, if it's also used for something else: if it holds any other files, if the Java service
runs as another account, or if it's a whole drive or a network folder. To have it locked, give it a folder of its own.

In `C:\Program Files`, where others can't change the program anyway, the program folder is also left as it is, with a
warning, if you keep other files in it.

To run the service as another account, stop it, set the account on its **Log On** tab in `services.msc`, then run
`install-service.ps1` again. It gives that account what it needs: reading `pvoutput.json`, and writing to
`LogDirectory`. With another account, `LogDirectory` can't be in the program folder, and `pvoutput.json` shouldn't be in
`LogDirectory`, because the account could then change the program or its settings. The installer tells you if you need
to move something. If you change the account and `LogDirectory`, the old account can still open the old log folder. To
stop that, delete the folder or remove the account under **Properties > Security**.

## New versions

Once a day, and when it starts, the service asks GitHub whether there's a newer version. If GitHub can't be reached, it
tries again an hour later. If there's a newer version:

- the [service log](#logs) says so, once a day until you update, with a link
- the first time, there's also a warning in the Windows Event Log
- `PowerwallUploader.exe test` shows it on its `Version:` line.

It never downloads or installs anything: you decide when to update. The check only contacts GitHub, and sends no
information about your system or your readings. GitHub sees your IP address and this program's name, as with any
download. To turn it off, set `"CheckForUpdates": false` in `pvoutput.json` and restart the
service.

To get an email instead, open this project's page on GitHub, click **Watch**, then **Custom**, and tick **Releases**.

## Updating to a new version

Your settings and history are kept: the zip doesn't contain `pvoutput.json`.

1. Read [CHANGELOG.md](CHANGELOG.md) for anything to change in `pvoutput.json`. Usually there's nothing. If the program
   isn't in `C:\Program Files`, also move anything out of its folder that isn't part of it, such as your own notes: the
   installer stops if it finds any, and nothing is uploaded in the meantime.
2. Download the new zip from [Releases](../../releases).
3. In PowerShell opened **as administrator**, paste these lines one at a time. Change the first one to the file you
   downloaded, and `C:\Program Files\PowerwallUploader` if you installed it somewhere else. If any line shows red error text,
   stop. Before the `Expand-Archive` line, nothing has changed yet: run `Start-Service PowerwallUploader`, fix the problem
   and start again. From that line on, go to **If the update fails**.

   ```powershell
   $zip = "$HOME\Downloads\PowerwallUploader-vX.Y.Z-win-x64.zip"
   $app = 'C:\Program Files\PowerwallUploader'
   Unblock-File -LiteralPath $zip
   Stop-Service PowerwallUploader
   Copy-Item -LiteralPath "$app\PowerwallUploader.exe" -Destination "$app\PowerwallUploader.exe.previous" -Force
   Expand-Archive -LiteralPath $zip -DestinationPath $app -Force
   cd $app
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   .\install-service.ps1
   ```

   The installer keeps your settings, [locks the new files](#what-the-installer-locks) and then starts the service. Don't
   start it yourself first: outside `C:\Program Files`, the new files aren't protected until then.

4. Wait 15 minutes, or 35 if your `StatusIntervalMinutes` is `15`. If your `PollSeconds` is more than `300`, wait twice
   that long as well. Then check the end of the [service log](#logs). The update worked if, after the newest `Starting`
   line, which shows the version, there's:
   - a `Reading` line, so the gateway is being read
   - a `<<<` line with at least one entry ending in `,1`, such as `20261224,10:05,1`, so PVOutput is accepting uploads.
     Entries are separated by `;`. There's none in dry-run mode, or between `EndTime` and midnight.

Readings missed while the service was stopped can't be fetched later, because the gateway only gives current values.

**If the update fails**, put the old program back, then report it (see [Support](#support)). Run the `$app = …` line
again first if you've closed that window:

```powershell
Stop-Service PowerwallUploader -ErrorAction SilentlyContinue
Copy-Item -LiteralPath "$app\PowerwallUploader.exe.previous" -Destination "$app\PowerwallUploader.exe" -Force
Start-Service PowerwallUploader
```

Then do the check in step 4 again.

### Updating from PVOutputService (version 2)

Version 3.0.0 has a new name, so it goes in a new folder. The installer copies your settings, replaces the old
`PVOutputService` service, and keeps using the same `LogDirectory`, so your history carries on. If the new service can't
start, it puts the old one back.

1. Download the new zip from [Releases](../../releases).
2. In PowerShell opened **as administrator**, paste these lines one at a time. Change the first one to the file you
   downloaded. If any line shows red error text, stop: the message says what to fix.

   ```powershell
   $zip = "$HOME\Downloads\PowerwallUploader-vX.Y.Z-win-x64.zip"
   $app = 'C:\Program Files\PowerwallUploader'
   Unblock-File -LiteralPath $zip
   Expand-Archive -LiteralPath $zip -DestinationPath $app
   cd $app
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
   .\install-service.ps1
   ```

3. Do the check in step 4 above.
4. Once you're happy with it, delete the old folder, normally `C:\Program Files\PVOutputService`. It still contains your
   old `pvoutput.json`. Keep it if your `LogDirectory`, the new program, or a settings file chosen with `PVOUTPUT_CONFIG`
   is in it.

If the new folder already has a `pvoutput.json`, for example from an earlier try, the installer uses that and copies
nothing. Check that its `LogDirectory` is the one the old service uses, because your history is there.

If you had set `PVOutputService` to run as another account, the installer stops and says what to do, because the new service
runs as `LocalSystem`. To use that account again afterwards, set it on the new service's **Log On** tab, then run
`install-service.ps1` again, which gives it the access it needs. If the update fails and the old service is put back, set its account again too.

To go back to version 2, run `.\uninstall-service.ps1` in the new folder, then `.\install-service.ps1` in the old one.
Before you do, copy the settings file you use now over `pvoutput.json` in the old folder.

## Configuration (`pvoutput.json`)

`pvoutput.json` is read from beside the exe, or from the path given by `--config <file>` or the `PVOUTPUT_CONFIG` environment variable.
Any setting can be overridden with an environment variable named `PVOUTPUT_<Section>__<Key>`, for example
`PVOUTPUT_PvOutput__DryRun`. Set them as **system** variables and restart the PC, because the service doesn't see your
user's. Restart the service after editing the config.

**Keep `ApiKey` and `LoginPassword` in `pvoutput.json`**, which is locked, not in a variable: every account on the PC can
read the system's variables. Earlier versions of this page recommended variables for them. If you did that, put the values
in `pvoutput.json`, delete the variables and restart the PC.

See [`pvoutput.sample.json`](src/PvOutput.Service/pvoutput.sample.json).

| Setting | Java ini | Default | Notes |
|---|---|---|---|
| `PvOutput.ApiKey` / `SystemId` | `key` / `sid` | — | Required |
| `PvOutput.ServiceUrl` | `service-url` | `https://pvoutput.org` | The Java build used plain http |
| `PvOutput.DryRun` | `service-dryrun` | `false` | Logs what would be sent |
| `PvOutput.StatusIntervalMinutes` | | `5` | Must match your PVOutput system's status interval |
| `PvOutput.EndTime` | `endtime` | `23:55` | No statuses after this time of day |
| `PvOutput.BatchSize` | | `30` | Up to 100 with a donation account |
| `PvOutput.MaxRetriesSoft` | `max-retries-soft` | `30` | After this many failed uploads in a row, try every 5 minutes instead of every minute. After a rate limit or a refused API key, it's every 5 minutes from the start |
| `PvOutput.MaxRetriesHard` | `max-retries-hard` | `40` | Give up on a status after PVOutput has rejected it, or left it out of its reply, this many times. It's tried by itself, at most every 5 minutes, then every 30. Outages don't count |
| `PvOutput.MaxHistoryDays` | | `14` | Drop unsent statuses older than this (90 with donation) |
| `PvOutput.CatchUpHours` | | `24` | On startup, unsent readings are queued again from as far back as `status.log` goes, up to `MaxHistoryDays`. This is how far to go back without one |
| `PvOutput.UploadTemperature` / `UploadVoltage` | `upload-temperature` / `upload-voltage` | `true` | |
| `LogDirectory` | `dir` | `C:\ProgramData\PowerwallUploader` | A full path, to a folder of its own so that it can be [locked](#what-the-installer-locks). Reading logs, `status.log`, `service-logs\` |
| `TimeZone` | `timezone` | Windows local | IANA or Windows id, e.g. `Australia/Sydney` |
| `CheckForUpdates` | | `true` | Ask GitHub once a day whether there's a newer version, and say so in the log. See [New versions](#new-versions) |
| `Powerwall.Url` | `url` | | `https://<gateway>/api/meters/aggregates` |
| `Powerwall.LoginUrl` / `LoginUser` / `LoginPassword` / `LoginEmail` | `login-url` / `login-user` / `login-pass` / `login-email` | user `customer` | Needed on firmware 20.49+ |
| `Powerwall.PollSeconds` | `poll` | `300` | |
| `Powerwall.Direction` | `direction` | `In` | `In` = consumption (load meter), `Out` = generation (solar meter) |
| `Powerwall.PowerField` / `VoltageField` | `power` / `voltage` | `instant_power` / none | |
| `Powerwall.SocUrl` / `SocParameter` | `soc-url` / `soc-parameter` | | Battery % to one of `v7`–`v12` |
| `Powerwall.Extended` | `v7`…`v12` | | `{ "v7": "battery.instant_power", … }`; meters: site, battery, load, solar, busway, frequency |
| `Powerwall.CertificateThumbprint` | | none | Pins the gateway's self-signed certificate; set by `import-ini` / `pin-cert` |
| `Powerwall.AllowSelfSignedCertificate` | | `false` | Insecure: trust *any* certificate (what the Java build did) |
| `Logging.LogLevel.Default` | | `Information` | Use `Debug` for gateway request tracing; applies to the console and log file |

## Commands

```
PowerwallUploader.exe                      run (as the service, or in a console window for testing)
PowerwallUploader.exe validate             check pvoutput.json, show the log folder in use, and exit
PowerwallUploader.exe test                 version, one gateway read + PVOutput credentials check, uploads nothing
PowerwallUploader.exe import-ini <dir>     convert the Java conf\pvoutput.ini + powerwall.ini (and pin the gateway cert)
PowerwallUploader.exe pin-cert             show the gateway certificate thumbprint for Powerwall.CertificateThumbprint
```

## Gateway certificate

The Powerwall gateway uses a self-signed certificate, so it can't be validated the normal way. The Java build
accepted any certificate, which would let anything on your network impersonate the gateway and receive the gateway
password. This service **pins** the certificate instead: it trusts the one certificate whose SHA-1 thumbprint is in
`Powerwall.CertificateThumbprint`, and nothing else.

If the gateway is reset or replaced, its certificate changes and polls fail with a message telling you to run
`PowerwallUploader.exe pin-cert` again. Update the thumbprint and restart the service. `AllowSelfSignedCertificate: true`
restores the Java behaviour, but only while `CertificateThumbprint` is empty, and it is not recommended.

## Logs

The log folder is normally [locked](#what-the-installer-locks), so open the files as administrator. To copy today's service
log to your desktop, in PowerShell opened **as administrator** (change the first line if you've set another
`LogDirectory`):

```powershell
$logs = 'C:\ProgramData\PowerwallUploader'
Copy-Item "$logs\service-logs\pvoutput-$((Get-Date).ToString('yyyy-MM-dd', [cultureinfo]::InvariantCulture)).log" ([Environment]::GetFolderPath('Desktop'))
```

- `<LogDirectory>\service-logs\pvoutput-yyyy-MM-dd.log`: the service log, kept for 30 days. Every upload is logged as `>>>`, PVOutput's reply as `<<<`. Verbosity follows `Logging.LogLevel`.
- Windows Event Log (Application, source `PowerwallUploader`): warnings and errors only.
- `<LogDirectory>\update-check.json`: the result of the last [check for a new version](#new-versions).
- `<LogDirectory>\PW0-yyyy-MM-dd.log`: one line per gateway reading (same format as the Java build).

## Scope

Only the Powerwall reader has been ported. The other readers (Aurora, Enphase, CurrentCost, …), BeanShell `rule=` scripts,
the web admin console and the weather logger are not included. [docs/how-it-works.md](docs/how-it-works.md) explains how
the Java behaviour was recovered and verified, if you want to add another reader.

## Support

All support goes through this repository's **[Issues](../../issues/new/choose)**: problems, questions and suggestions.
[Search the existing ones](../../issues?q=is%3Aissue) first, including closed ones, and report one problem per issue.

This is a free tool, written and maintained in spare time. It comes with no warranty (see the [licence](LICENSE)), and
there's no guaranteed response time.

- **Setup and install:** only limited help, if any, can be given. If a step in this README is wrong or unclear, that *is*
  worth reporting.
- **Bugs in how it runs** (data missing or wrong on PVOutput, the service stopping) are the most useful reports.
  **Attach the [service log](#logs) for the day of the problem**, and for the day before if it started overnight.
  Without it, it's usually impossible to tell what happened.
- **Not covered:** your PC, network, Powerwall or PVOutput account. This project isn't affiliated with Tesla or PVOutput.

**Remove your location first.** Up to version 2.0.1, the log's `PVOutput system:` line, and the line starting with `OK`
under `PVOutput:` in the output of `test`, can include your postcode and your home's coordinates. Delete those lines
before posting. The rest of the log contains your PVOutput system ID, your gateway's address and your readings, but not
your API key or gateway password. Have a quick look before attaching it anyway.

To report a security problem in the program itself, see [SECURITY.md](SECURITY.md).

**Never post** your `pvoutput.json`, PVOutput API key or gateway password. If you do by mistake, treat it as exposed even
if you delete it quickly, and replace each one you posted (`pvoutput.json` contains both):

- **PVOutput API key:** create a new one in PVOutput's settings, and put it in `PvOutput.ApiKey`.
- **Gateway password:** change the customer password on the gateway itself, and put the new one in
  `Powerwall.LoginPassword`. A new API key doesn't protect the gateway.

If you set one with an environment variable (`PVOUTPUT_PvOutput__ApiKey` or `PVOUTPUT_Powerwall__LoginPassword`), change it
there, because that overrides `pvoutput.json`, and restart the PC so that the service gets the new value.

Then restart the service and check that both work, in PowerShell opened **as administrator**:

```powershell
cd 'C:\Program Files\PowerwallUploader'
Restart-Service PowerwallUploader
.\PowerwallUploader.exe test
```

## Building

To change the code, see [CONTRIBUTING.md](CONTRIBUTING.md).

```
dotnet test
dotnet publish src/PvOutput.Service -c Release -r win-x64 -o publish
```

GitHub Actions builds and tests every push and pull request, and installs the result as a real service on Windows x64
and Arm.

### Releasing

1. Bump `<Version>` in `Directory.Build.props` and add a `CHANGELOG.md` entry, in the pull request.
2. After it's merged: `git checkout main && git pull && git tag vX.Y.Z && git push origin vX.Y.Z`.

The tag starts a build that creates the GitHub release, writes its notes, and attaches the zip and its checksum with a
signed record (attestation) of how it was built. Push the tag rather than
drafting the release on GitHub, because the build writes the release notes itself.

## Licence

Apache License 2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE). This is based on the PVOutput Integration Service, © 2011 pvoutput.org.
