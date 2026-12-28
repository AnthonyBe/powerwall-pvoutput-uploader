# How the Java behaviour was recovered and verified

## Sources

- **Public source**: [bitbucket.org/pvoutput/pvoutput-integration-service](https://bitbucket.org/pvoutput/pvoutput-integration-service) is at **v1.4.7.1**.
  It has no Powerwall reader.
- **Live binary**: the installed `lib/org.pvoutput.integration.jar` is **v1.5.5.2** (March 2021). Its changelog adds Powerwall
  support (1.5.0), v7–v12 (1.5.1), state of charge (1.5.2) and gateway login (1.5.5.1).
  `PowerwallLogReader` and `PowerwallLogReader$PowerwallFileWriter` were read with the JDK's own `javap -c -p`.
- **Live logs**: `pvoutput.log*` record every `addbatchstatus` request, and `PW0-*.log` record every gateway reading.
  Together they give exact input/output pairs.

## Powerwall reader (from bytecode)

| Behaviour | Detail |
|---|---|
| Certificate | Java accepted **any** gateway certificate. The port pins one thumbprint instead (see README). |
| Login | `POST login-url` with JSON `{"username": login-user or "customer", "password": login-pass, ["email": login-email,] "force_sm_off": false}`. Success = an `AuthCookie` cookie. A 401/403 on a read clears the session. |
| Meter | `direction=in` → `load`, `out` → `solar` |
| Power | `(int)` of `meter[power or "instant_power"]`. Java `intValue()` truncates toward zero. |
| Voltage | `meter[voltage]` if configured |
| Time | `meter.last_communication_time` |
| v7–v12 | `"meter.field"`, split on `.` and read from the aggregates root |
| State of charge | `GET soc-url` → `percentage` → `soc-parameter`. Applied after v7–v12, so it overrides them. |
| File prefix | `PW` + reader index → `PW0-yyyy-MM-dd.log` |

## Controller behaviour (from logs)

| Behaviour | Evidence |
|---|---|
| A reading goes to the nearest slot **by whole minutes, seconds ignored** (`:x3`/`:x4` round up) | 22:29:42 → 22:30, 17:47:30 → 17:45, 17:52:30 → 17:50 |
| The status is sent at the first upload cycle (every 60 s) after the reading | upload at 22:29:48 for a 22:29:42 reading |
| The 00:00 slot is never sent; nothing is sent after `endtime` | no `,00:00,` upload on any day; "Output stop at 1435 minutes" |
| A connection error retries every minute | `Connect to pvoutput.org:80 timed out`, then resent at +1 min |
| Wire format | `yyyyMMdd,HH:mm,-1,-1,-1.0,<int power>,<temp 0.0>,<volt 0.0>,<v7..v12 0.###>` for consumption |

## Where the port differs on purpose

| Java | This service | Why |
|---|---|---|
| Drops a status after `max-retries-hard` failed uploads | Keeps it until it's sent, or older than `MaxHistoryDays` | The Java limit lost data in any outage longer than about 80 minutes |
| Retries a rejected batch as it is | On HTTP 400, halves the batch until it finds the status PVOutput rejects, sets that one aside and sends the rest | One bad status blocked, then lost, every status sent with it |
| Retries every minute, then every 5 after `max-retries-soft` | The same for connection problems, but every 5 minutes from the start after a rate limit or a refused API key | Asking every minute can't help, and uses up the hourly limit |

A status that's set aside is tried again by itself, because PVOutput can also answer 400 for a reason that passes. The
first three tries are 5 minutes apart and the rest 30, with never more than one such try in 5 minutes. It's given up after
`MaxRetriesHard` tries, or when it's older than `MaxHistoryDays`. It isn't written to `status.log`, so a restart starts again. A status that
PVOutput leaves out of its reply is handled the same way.

The queue is only in memory. After a restart it's rebuilt from the readings in the `PW0-*.log` files that aren't in
`status.log`, going back as far as `status.log` does, up to `MaxHistoryDays`. Before its oldest entry there's no telling
what was sent, so without one only the last `CatchUpHours` are queued.

Each upload cycle makes one request at most. When 8 batches in a row are refused, PVOutput isn't accepting anything, so
the service tries every 5 minutes until it does.

## New version check

`UpdateCheckWorker` asks GitHub's `releases/latest` at start-up and once a day, separately from polling and uploading. It
only reads the tag, ignores anything that isn't `X.Y.Z`, and always links to a fixed page rather than one from the reply.
The answer is saved in `update-check.json`, which `test` reads. The first message about a version is a warning, so it
reaches the Windows Event Log. Later ones are information. After a failure it tries again in an hour, and only the first
of several failures in a row is logged. A failure changes nothing else.

There's deliberately no automatic update. The service runs as LocalSystem, so installing whatever a release contains would
give anyone who took over the GitHub account full control of every user's PC. `solaredge-pvoutput-uploader` works the same
way.

## Permissions

The service runs as LocalSystem, so whoever can replace the program gets its rights. `install-service.ps1` therefore locks
the program folder wherever it is, instead of insisting on Program Files, so people can use their own programs folder. It
checks everything first, and stops without changing anything if the folder holds anything else, so it can't lock a shared
folder. If other accounts can't change the folder or the program in it anyway, as in Program Files, it leaves it alone and
carries on. Links, hard links included, count as something else, because changing their permissions would change another
file. Settings from version 2 are only copied once all of that is fine.

The log folder is different: 3.0.0 didn't lock it, and it can be shared with the Java service or other programs. It's locked
only if everything in it is this program's. Otherwise it's left alone with a warning, and a problem with locking it never
stops the installation.

If the service runs as another account, the script asks you to stop it first. Locking the folders while it runs could take
away its access to its own logs, and then a status that PVOutput had accepted could be sent again. That
account also can't have its logs in the program folder, where it could change the program.

Folders above are never changed, because that would affect other programs. If other accounts could rename one, the script
only warns.

Neither client follows redirects, because .NET would send the API key's header, or the login with the password, to wherever
they lead. A redirect counts as a connection problem, so the status stays queued.

## Verification

`ParityTests.Optional_full_log_parity` replays PW0 reading files through the new code and compares the result with what the
Java service uploaded. Set `PVOUTPUT_PARITY_DIR` to a folder containing `PVOutput/logs/pvoutput.log` and `PVOutput_Logs/PW0-*.log`.
For October–November 2025 and November–December 2026, **4,218 of 4,218** comparable uploads matched byte-for-byte, and
no extra slots were produced. (Slots whose source reading wasn't in the copied files were excluded.)
