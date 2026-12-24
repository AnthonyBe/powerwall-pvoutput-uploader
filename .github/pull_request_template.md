<!--
Title: "x.y.z: summary" for a release, otherwise "Docs: ", "CI: ", "Build: " or "Tests: " and a summary.

PRs are squash merged, so this title and description become the commit message on main.
Keep every heading and list item, and delete the comments. The "PR description" check fails while something is missing.
See CONTRIBUTING.md for the whole process.

Lists: tick an item only if you did it. If it doesn't apply, leave it unticked and add "N/A: reason" to the end of it.
Don't reword or delete items. Every list except the last can be replaced as a whole with "N/A: reason".
-->

## Why

<!-- What was wrong or missing, and what the person running the service will notice. -->

## Changes

<!-- One bullet per change: name the file or class, what changed and why. -->

## Service standards

<!-- The mistakes that cost users data or safety. -->

- [ ] No reading is lost, and nothing PVOutput accepted is sent again: failures stay queued, and `status.log` is kept
- [ ] No extra PVOutput requests: every loop and retry has a limit
- [ ] No PVOutput API key or gateway password can reach a log, an error message or the screen
- [ ] Secrets only travel over HTTPS, and only the pinned gateway certificate is trusted
- [ ] Uploads are still the same as the Java service's, byte for byte (`ParityTests`), unless the change is meant to alter them
- [ ] Times are right across time zones and daylight-saving changes (the gateway's have an offset, PVOutput's are local)
- [ ] Existing `pvoutput.json`, `PW0-*.log` and `status.log` files still work, and new settings have defaults, checks and a row in the README
- [ ] `pvoutput.json` stays readable by Administrators and SYSTEM only

## Testing

<!-- Paste the real summary from `./scripts/check.ps1`, plus anything else you ran. Say what was NOT tested, and whether it ran against a real gateway or PVOutput. -->

```text
```

## Breaking changes

<!-- What someone updating must do, or "None". -->

## Related issues

<!-- "Closes #123", "Part of #123", or "None". -->

## Checklist

- [ ] `CHANGELOG.md` and `README.md` match the change
- [ ] I added tests that fail without this change
- [ ] New and existing tests pass, with no new warnings
- [ ] Code that is hard to understand has comments explaining why
- [ ] A new sub-agent that did not write the change reviewed it, and every finding is fixed or answered
- [ ] CodeRabbit reviewed the latest code, and every finding is fixed or answered
- [ ] Changes this depends on are merged and published
- [ ] No API keys, passwords, system IDs or personal data in the code, tests or output above
