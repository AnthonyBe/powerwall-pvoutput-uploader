# Instructions for AI agents

Follow [CONTRIBUTING.md](CONTRIBUTING.md) for every change. In addition:

- Never push to `main`, merge a pull request, push a tag or publish a release. The maintainer does those.
- Run `scripts/check.ps1` and paste its real output. Never write or edit results by hand, and say plainly what you did
  not test.
- Tick a checklist item only if you did it in this change.
- Give the reviewing sub-agent the diff and `CONTRIBUTING.md`, not your own reasoning.
- Comment `@coderabbitai review` when you open a pull request and after each round of fixes. Gather the fixes first.
- Never call the live PVOutput API or a real gateway from a test.
- Check PVOutput's current API documentation before relying on how a call behaves.
- Any log line about something still to come must say when it will happen.
- Use Australian English in documentation, code comments and messages.

[docs/how-it-works.md](docs/how-it-works.md) explains how the service works and why. Update it when a design decision
changes.
