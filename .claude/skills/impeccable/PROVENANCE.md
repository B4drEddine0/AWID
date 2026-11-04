# Impeccable skill (vendored, instructions only)

* Upstream: https://github.com/pbakaus/impeccable (Apache 2.0, see `LICENSE` and `NOTICE.md`)
* Pinned commit: `695cea5c6d1cbd420fc331375c7ef126a774e5f7` (skill version 4.8.0, 2026-11-04)
* Copied from `.claude/skills/impeccable/` at that commit, unmodified.

## Deliberately left out

* `scripts/` (the `impeccable` launcher, its engine download, font index, browser scripts). Without it the
  skill uses its documented "Launcher unavailable" path and reads `PRODUCT.md` / `DESIGN.md` directly.
  No binary is downloaded, nothing is installed under `~/.impeccable`, and no telemetry can be sent.
* `reference/hooks.md`, `reference/doctor.md`: they install or repair a Claude Code hook in `settings.json`.
  No hook is installed for this project.
* `reference/live.md`, `reference/live-setup.md`, `reference/generate.md`: live mode, which can start an
  agent CLI with approvals turned off. Do not use `live` or `generate`.

No global Claude Code configuration was changed. To update, repeat the copy from a newer pinned commit and
review the diff before committing it.

`.impeccable/config.json` sets `"telemetry": false` for the project as well, so telemetry stays off even if
someone later runs the full Impeccable CLI in this repository.
