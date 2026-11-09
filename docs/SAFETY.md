# Scope, privacy and limitations

Maintenance is manual: select, analyze, review exact consequences, then approve. Saving a rule or cookie preference never saves approval. Changed, protected, in-use or unsupported targets are held. No automatic restart, broad registry cleanup, driver installation, forced browser closure, secure erase or free-space wiping is provided.

Progress percentages describe reviewed targets processed, including held or skipped outcomes. They do not measure successful deletion, bytes reclaimed or time remaining. Scans without a known total remain indeterminate. Collapsible outcome groups and history details retain every target path and result; a completed progress bar does not mean every action succeeded.

## Cleanup

The cleaner supports narrowly recognized Windows/user temporary data, browser/application caches, old diagnostics and Recent shortcuts. Custom rules select folder, filename, age and recursion; eligible custom files use Recycle Bin. Known cache/history cleanup may permanently delete reviewed files. Recycle Bin emptying has a separate irreversible per-volume review; new arrivals between review and the Windows operation can also be removed.

Cookies use a separate record transaction with creation-time range and saved domains to keep, including subdomains. Exact Chromium schema 24 and Firefox schemas 15–17 are supported only when actual columns/indexes, profile identity and closed-app evidence match. Unknown schemas and pending WAL/shared-memory/nonempty journals stay held. Kept/unselected records are verified; generic file cleanup cannot delete cookie databases or sidecars. Cookie removal may sign users out, offers no undo and does not promise smaller database files. Sync or later visits can recreate data.

Passwords, bookmarks, session recovery, extensions, offline site data, game saves, projects and protected paths stay outside general cleanup. Firefox history remains in Firefox because its database also contains bookmarks. Registered custom browser profiles are cache-only. Time/domain history filters, arbitrary application profiles and system servicing cleanup remain incomplete.

## Applications and activity

Update discovery is broader than direct installer support. Direct MSI, eligible signed Inno and a narrowly pinned Notepad++ NSIS profile require exact identity, architecture, scope, dependency, restart and post-state evidence. Other apps have source/vendor guidance and Windows Installed Apps routes. Arbitrary registry commands and installer metadata switches are not executed. Supported removal has its own review; leftovers and user data are not automatically junk. Fixture success does not substitute for real installer acceptance in a disposable environment.

CPU temperature and non-NVIDIA GPU sensors are unavailable. Drive/security/provider access varies by hardware, Windows edition and privileges. Missing data is not zero or an all-clear. Mixed-DPI, assistive-technology, browser relaunch/sign-in and crash/power-loss acceptance need continued testing on suitable disposable profiles or systems.

## Local data

Preferences and bounded history stay in the selected local profile. Cookie controls persist only supplied keep domains and range; analysis reads cookie records locally without decrypting values or displaying their contents. Process command lines/document titles are not retained. Approved action history may contain exact local paths; startup backups contain exact registrations. Exports require review and redaction. There is no automatic upload or app telemetry.

Manual WinGet checks contact configured supported official sources; an approved eligible update downloads its reviewed payload. External source/vendor buttons open only validated destinations when clicked. Native cleanup tests use generated files/databases, never personal data; external navigation and updater/removal fixtures use fake backends.
