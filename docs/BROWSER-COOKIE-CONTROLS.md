# Browser cookie controls

PC Dashboard can remove reviewed cookie **records**, while retaining chosen domains and cookies outside a creation-time range. It does not replace the database, decrypt cookies, compact it, or promise reclaimed space. History, saved passwords, bookmarks, tab-session restore files and offline site data are outside this adapter.

All built-in cookie categories use these controls. Generic cleanup, custom rules and recycling reject cookie databases and their sidecars, so they cannot bypass the keep list. Registered portable/custom browser profiles remain cache-only.

## Supported schemas

| Browser database | Accepted versions | Version evidence |
|---|---|---|
| Chromium-family `Cookies` | 24 | Exact `meta.version` and `meta.last_compatible_version` values |
| Edge `Cookies`, observed metadata variant | 24 | The same base schema plus exactly two appended nullable `INTEGER` fields: `is_edgelegacycookie`, `browser_provenance`; accepted only for the built-in `edge` source |
| Firefox `cookies.sqlite` | 15, 16, 17 | `PRAGMA user_version` |

Version numbers alone are insufficient. The adapter also checks the exact cookie columns, declared types, nullability, primary key and unique index. Unexpected tables, indexes, triggers, views, generated columns or foreign-key behavior are held. It runs SQLite's integrity check and never upgrades, repairs or resets an unfamiliar database.

The Chromium contract follows its [version-24 cookie schema](https://chromium.googlesource.com/chromium/src/+/HEAD/net/extras/sqlite/sqlite_persistent_cookie_store.cc). Firefox's [schema and migrations](https://raw.githubusercontent.com/mozilla-firefox/firefox/main/netwerk/cookie/CookiePersistentStorage.cpp) establish the supported 15–17 layouts; version 17 adds `updateTime`, while creation-time filtering continues to use `creationTime`. Support is conditional on the actual database, not merely the browser's name or release version.

The Edge variant comes from direct schema evidence produced by signed Edge `157.0.4341.42` in a new disposable profile. Its two fields are opaque metadata: the adapter does not infer their meaning or alter them in retained records. Their SQLite types and bytes enter the same record hashes as every other column. Different field names, order, types, nullability, additional fields or a newer version are held; this variant is never inferred for Chrome, Brave, Opera or Firefox. See the generated schema in native Edge evidence (local validation report, excluded from this export).

## What the controls mean

- **Keep domains:** `example.com` keeps both that host and its subdomains, such as `login.example.com`. It does not match `notexample.com` or `example.com.other.test`. Entries normalize case, a leading/trailing dot and internationalized names; duplicates collapse. URLs, paths, ports and wildcards are rejected. IP addresses are accepted.
- **Created:** all time, past hour, past 24 hours, past 7 days, or past 4 weeks. These use cookie creation time, not last access, expiry or update time. Chromium stores creation microseconds from 1601; Firefox uses microseconds from 1970. The range begins inclusively at the cutoff fixed during analysis and ends at analysis time. The approved selection stays fixed during review.
- Cookies with unknown hosts, invalid timestamps or future creation times are preserved and counted separately. A keep-domain match also preserves the cookie. Removing cookies can sign users out; later visits or browser synchronization may recreate them.

Only manually entered keep domains and the chosen range are saved as preferences. Discovered cookie domains, names and values are not exposed in the plan, History or reports. Opaque encrypted values are compared in memory without decryption; temporary hash buffers are cleared.

## Analysis and execution

The browser and its background processes must be closed. Existing process/resource guards run before analysis, before execution and again before commit. Protected paths apply independently inside the adapter, including protections added after analysis.

Analysis pins native file and ancestor identities and denies writes/replacement while reading an immutable, read-only SQLite snapshot. Existing WAL, SHM or nonempty rollback journals are held: close the browser normally, or reopen and close it to let it checkpoint, then analyze again. The adapter never deletes a sidecar to make a database eligible. A normal zero-byte rollback journal is supported because [Chromium uses TRUNCATE journaling](https://raw.githubusercontent.com/chromium/chromium/main/sql/database.cc).

Approval is bound to one immutable plan, one manager session and a ten-minute monotonic expiry, and can be used once. Execution verifies SQLite's actual Windows handle using [the native-handle file control](https://sqlite.org/releaselog/3_15_1.html), then starts a [`BEGIN IMMEDIATE` transaction](https://www.sqlite.org/lang_transaction.html). Schema and every analyzed record are checked again. Only approved row identities are deleted; hashes of all retained records must still match before commit. Native path leases remain held through rollback and database closure.

SQLite manages its own transaction journals. An approved empty rollback journal uses connection-local TRUNCATE mode; WAL databases remain WAL. Cancellation or a failed precommit check rolls back the transaction. Commit is a short noncancellable boundary using FULL synchronization. Reopened verification checks the resulting schema and retained records; an uncertain commit, rollback or verification result is reported as **Unverified**, not success. Separate databases are separate transactions, not one all-or-nothing cleanup batch.

Bounds are 128 MiB per database, 50,000 cookie records, 1 MiB per value, 256 keep entries and 256 supplied protected paths. Analysis and precommit work have a 20-second budget; postcommit verification has a separate five-second budget. No database copies or backup cookies are written by this adapter.

## Evidence and remaining acceptance

The targeted suite passed **36/36 groups**: 25 generated-SQLite transaction groups and 11 preference/bypass groups. Coverage includes Chromium, the exact Edge variant and Firefox schemas; opaque encrypted/container/Edge-metadata preservation; keep-domain and time boundaries; WAL mode; residual/new sidecars; schema corruption; locks; hard links; native ancestor leases; cancellation/restart rollback; reopen verification; and single-use approval. The four Edge groups include null and extreme integer values, changed-metadata rejection, browser-source isolation and strict layout negatives. These are included in the aggregate console suite. The prior v0.5 coordinated release evidence remains available here (local validation report, excluded from this export); current release totals are recorded separately.

Native acceptance now passes **25/25 checks each** with installed signed Chrome `156.0.8078.80` and Edge `157.0.4341.42`. The harness creates a fresh user-data directory, uses loopback HTTP pages to establish three persistent HttpOnly local sessions, closes the browser normally, calls the production cookie manager, then relaunches the same generated profile. The removed session is absent, the kept host and its subdomain remain authenticated to the generated server, and localStorage survives at all three origins. Existing History, Preferences, Login Data and Local State files are compared byte-for-byte before relaunch; the report lists which files existed. Both process trees exited gracefully with no forced termination, and both generated profiles were removed. Reports contain only public browser versions/hashes, generated schema metadata, fixed filenames and check results: Chrome (local validation report, excluded from this export), Edge (local validation report, excluded from this export).

The browser is launched suspended and assigned to its own [Windows job](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects) before it can create children. The harness verifies the [DevTools](https://chromedevtools.github.io/devtools-protocol/tot/Browser/) endpoint's browser PID belongs to that job and confirms the exact generated `--user-data-dir` before navigation or close. This follows Chrome's [separate-profile remote-debugging requirement](https://developer.chrome.com/blog/remote-debugging-port). A fixture-only guard checks that owned job is empty and performs native resource checks on the exact generated database files; production global browser-process guards are unchanged, allowing unrelated personal browsers to remain open during acceptance. The time-range boundary uses an injected future clock to prove native rows outside the range are retained; the deletion plan uses the actual system clock.

To repeat from a source checkout with the SDK environment configured:

```powershell
./scripts/Verify-BrowserCookies.ps1 -Browser Chrome
./scripts/Verify-BrowserCookies.ps1 -Browser Edge -Report docs/browser-cookie-native-acceptance-edge.json
```

This is manual native acceptance, not an automatic CI browser action. No personal cookie database, real account or sign-in is used. Firefox native relaunch, real-site authentication, synchronization/extensions, crash/power-loss and live browser-restart races remain disposable-profile or VM acceptance work. The generated SQLite suite already checks rollback when the guard reports a restart before commit. Unrecognized schemas and residual journals continue to use the browser's own controls; this increment adds no selective history adapter.
