# Changelog

## 3.1.0 — 2026-12-28

**After updating, run `install-service.ps1`** instead of starting the service yourself. The README's update steps now
include it.

### Security
- `install-service.ps1` locks the program folder so that only administrators can change it, wherever it is. The service has
  full rights on the PC, so anyone who could replace the program had them too. `C:\Program Files` was already safe; a
  folder such as `D:\Application\PowerwallUploader` wasn't. The script stops, changing nothing, if others can change
  that folder and it also holds other things, if it isn't on an NTFS or ReFS drive in the PC, or if it's a link.
- It also locks `LogDirectory`, if that's only used by this program. Other accounts on the PC could read your energy use,
  which shows when people are home, and add readings that would then be uploaded. **You now need to be an administrator to
  open the logs**: see *Logs* in the README. A folder that's also used for something else is left alone, with a warning.
- `import-ini` creates `pvoutput.json` so that only administrators can open it. Until the installer ran, every account could
  read the API key and gateway password in it.
- The README no longer recommends environment variables for the API key and gateway password, because every account can read
  them. The installer warns if you use them. Put them in `pvoutput.json` instead.
- The API key and gateway password are never sent on if a server answers with a redirect. If you use an address that
  redirects, the log now says which setting needs the final address.
- The installer warns if other accounts could rename a folder above the program, settings or logs.

### Changed
- If the service is set to another account, running `install-service.ps1` again gives that account the access it needs. It
  used to remove its access to `pvoutput.json`. Its `LogDirectory` can no longer be in the program folder, because the
  account could then change files there. The script asks you to stop the service first if it's running as that account.
- An empty `PVOUTPUT_CONFIG` variable counts as not set. The program used to stop with an error.

### Releases
- Each release has a checksum (`SHA256SUMS.txt`) and a signed record from GitHub of how the zip was built. The README says
  how to check it.
- The GitHub Actions that build a release are pinned to exact commits.

### Documentation
- README: how to install to a different folder, and what the installer locks.
- New `SECURITY.md`: how to report a security problem privately.

## 3.0.0 — 2026-12-25

**This version has a new name, so updating is different this once.** Follow *Updating from PVOutputService (version 2)* in
the README. Your settings and history are kept.

### Renamed
- PVOutput Integration Service (.NET) is now **Powerwall PVOutput Uploader**, because it only supports the Tesla
  Powerwall. The old name was almost the same as that of the Java service, which supports many devices.

  | | Before | Now |
  |---|---|---|
  | Repository | `pvoutput-integration-service-dotnet` | `powerwall-pvoutput-uploader` |
  | Program | `PVOutputService.exe` | `PowerwallUploader.exe` |
  | Windows service and Event Log source | `PVOutputService` | `PowerwallUploader` |
  | Folder in the README | `C:\Program Files\PVOutputService` | `C:\Program Files\PowerwallUploader` |
  | Default `LogDirectory` | `C:\ProgramData\PVOutputService` (up to 2.0.1: `D:\Applications\PVOutput`) | `C:\ProgramData\PowerwallUploader` |

- `pvoutput.json`, `status.log`, the `PW0-*.log` files and the `PVOUTPUT_` environment variables keep their names.

### Added
- **The service tells you when there's a new version.** It asks GitHub once a day, and says so in the log, and the first
  time in the Windows Event Log too. `test` shows it as well. It never installs anything, and only sends GitHub the program's
  name. Turn it off with `"CheckForUpdates": false`.
- `install-service.ps1` takes over from `PVOutputService`: it copies the settings, replaces the service, and puts the old
  one back if the new one can't start. If your settings have no `LogDirectory`, it stops and says what to add, because the
  default has changed.
- `validate` shows the log folder in use.

### Changed
- `LogDirectory` must be a full path. Windows starts services in `System32`, so a relative one ended up there.

### Removed
- `-ServiceName` on both scripts. The service is always called `PowerwallUploader`. An old service with another name is still
  found and replaced.

### Fixed
- `install-service.ps1` protects the settings file that the service uses, also when it's chosen with `PVOUTPUT_CONFIG`.

### Documentation
- README: moving from the Java service adds its latest `status.log` just before the switch, so that statuses it sent in
  the meantime aren't uploaded twice.
- README: going back to the Java service uses the log folder that's in use, and only starts the Java service
  once the copy has worked.
- README: the check after an update allows for a long `PollSeconds`.

## 2.0.2 — 2026-12-24

**Before updating:** if your `pvoutput.json` has no `LogDirectory`, add `"LogDirectory": "D:\\Applications\\PVOutput"`
to keep using your existing files, because the default has changed. Files made by `import-ini` or from the sample already
have it.

**After updating:** run `install-service.ps1` once more, which repairs the permissions and settings listed under
*Fixed: installing*. See *Updating to a new version* in the README.

### Privacy
- The log and the output of `test` no longer include your postcode and your home's coordinates, which PVOutput sends
  with the system's details. **Logs from earlier versions can still contain them:** delete the `PVOutput system:` lines
  before posting one.

### Fixed: lost data
- An outage of PVOutput or your internet connection no longer loses data. Statuses were dropped after 40 failed tries,
  about 80 minutes. They now stay queued until they're sent, or older than `MaxHistoryDays`. The same goes for a refused
  API key.
- After a restart, everything that wasn't sent is queued again, as far back as `status.log` goes and up to
  `MaxHistoryDays`. It was only the last 24 hours.
- One status that PVOutput rejects no longer takes the rest of its batch with it. The service finds it, sets it aside,
  sends the others, and tries it again by itself.
- A status that PVOutput accepted isn't sent again when `status.log` can't be written.
- If a reading can't be saved to disk, it's still uploaded.
- A saved readings file that can't be read no longer stops the service from starting.

### Fixed: installing
- `install-service.ps1` removes everyone else's access to `pvoutput.json`. Extra permissions the file already had were
  kept, and on Windows in some languages the step failed without saying so.
- Running `install-service.ps1` again no longer removes the quotes around the program's path in the service's settings.
- Both scripts stop if one of their steps fails.
- The default `LogDirectory` is `C:\ProgramData\PVOutputService`. The old one was on drive `D:`, so on a PC without one,
  nothing was uploaded and no log was written. `validate` and `test` now check that the folder can be written to.

### Fixed: other
- After PVOutput's rate limit is reached, or it refuses the API key, uploads are tried every 5 minutes instead of every
  minute.
- `pin-cert` follows the `PVOUTPUT_Powerwall__Url` environment variable, like the service does.
- File names always use the Western calendar. On Windows set to Thai or Arabic (Saudi Arabia), for example, they had
  another year. Readings saved under the old names are still used.
- `PvOutput.EndTime` must be written as `23:55` in every language. On some, `validate` also accepted other forms, such
  as `23.55`.

### Logging
- Lines about trying again say when.
- Only the first failed upload of each kind in a row is a warning or an error, so an outage doesn't fill the Windows Event
  Log. The log says when PVOutput is answering again.

### Changed settings
- `PvOutput.MaxRetriesSoft`: after this many failed uploads in a row, try every 5 minutes.
- `PvOutput.MaxRetriesHard`: give up on a status after PVOutput has refused it this many times. Outages don't count.

### Dependencies
- Microsoft.Extensions.Hosting, Hosting.WindowsServices and Logging.Abstractions 10.0.0 → 10.0.16 (#7).

### Documentation
- README: added steps for a new install without the Java service, updating to a new version, and support.
- Added a bug report form.
- Corrected what `AllowSelfSignedCertificate` does when a certificate is pinned, and the 2.0.1 notes about `pin-cert`.

## 2.0.1 — 2026-12-03

Fixes from the CodeRabbit review of 2.0.0.

- **Security:** the gateway certificate is pinned (`Powerwall.CertificateThumbprint`) instead of trusting any certificate.
  `import-ini` pins it automatically, and the new `pin-cert` command shows the thumbprint. `AllowSelfSignedCertificate`
  now defaults to `false`.
  If you configured 2.0.0 by hand, unzip the new version first, run its `PVOutputService.exe pin-cert` (2.0.0 doesn't have
  that command) and add the thumbprint before starting the service.
- **Security:** `PvOutput.ServiceUrl` and every gateway URL must be `https://`, so the API key and gateway password are
  never sent in cleartext. Plain `http://` is allowed only for localhost.
- **Fix:** `install-service.ps1` failed on Windows PowerShell 5.1, the default `powershell.exe`.
- **Fix:** a timeout reading the battery state of charge no longer throws away that poll's reading.
- **Fix:** with polling faster than the status interval, a slot is held until 3 minutes after its time, so the last
  reading belonging to it isn't missed.
- **Fix:** `import-ini` decodes Java `.properties` escapes (for example `\\` in a password) and continuation lines.
- **Fix:** `status.log` is pruned atomically, and a slot is recorded as sent only after it is written to disk.
- **Fix:** the log file honours `Logging.LogLevel` from `pvoutput.json`.
- **Docs:** the rollback steps now copy `status.log` back to the Java service, so it doesn't re-upload.

## 2.0.0 — 2026-12-03

First release of the .NET port. Replaces the Java service (v1.5.5.2) for Tesla Powerwall users.

- Windows service built on .NET 10, published as one self-contained `PVOutputService.exe`. No JRE or .NET install needed.
- JSON configuration (`pvoutput.json`) replaces `pvoutput.ini` + `powerwall.ini`; `PVOutputService.exe import-ini` converts them.
- Powerwall reader ported from v1.5.5.x: gateway login (firmware 20.49+), load/solar power, voltage, v7–v12 meter mappings and state of charge.
- Uploads are byte-identical to the Java build: checked against 4,218 statuses the Java service sent.
- Reading log files (`PW0-yyyy-MM-dd.log`) and `status.log` keep the Java formats, so history carries over and you can roll back.
- Changes from the Java build:
  - Uploads use HTTPS, and the API key goes in request headers instead of the URL.
  - The gateway login body is proper JSON (a quote in the password no longer breaks it).
  - A failed gateway login is reported clearly instead of carrying on unauthenticated.
  - Unsent readings from the last 24 h are re-queued on startup.
  - Daily log files with 30-day retention; warnings and errors also go to the Windows Event Log.
  - `PVOutputService.exe test` checks the gateway and PVOutput credentials without uploading.
- Not ported: the other 19 device readers, BeanShell `rule=` scripts, the web admin console and the weather logger.
