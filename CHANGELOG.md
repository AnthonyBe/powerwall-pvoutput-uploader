# Changelog

## Unreleased

### Documentation
- README: added steps for a new install without the Java service, updating to a new version, and support.
- Added a bug report form.
- README: up to 2.0.1, the log and the output of `test` can include your postcode and coordinates. Remove those lines
  before posting them.

### Fixed
- `PvOutput.EndTime` must be written as `23:55` in every language. On some, `validate` also accepted other forms, such
  as `23.55`.

## 2.0.1 — 2026-12-03

Fixes from the CodeRabbit review of 2.0.0.

- **Security:** the gateway certificate is pinned (`Powerwall.CertificateThumbprint`) instead of trusting any certificate.
  `import-ini` pins it automatically, and the new `pin-cert` command shows the thumbprint. `AllowSelfSignedCertificate`
  now defaults to `false`.
  If you configured 2.0.0 by hand, run `PVOutputService.exe pin-cert` and add the thumbprint before upgrading.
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
