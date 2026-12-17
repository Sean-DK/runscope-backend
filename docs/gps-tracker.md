# GPS tracker support (work in progress)

Lets a runner race without their phone: a small GPS tracker (planned: Queclink
GL30MG) reports their position, and RunScope treats it like the phone would.

## How it works

- **Linking.** On the You page the runner enters the tracker's IMEI (15 digits,
  Luhn-checked) and its command password. The password is stored encrypted
  with ASP.NET Data Protection (keys live in the `dataprotection_keys` volume).
  The server queues a harmless test command; the link is confirmed when the
  tracker acknowledges it. A wrong password is just ignored by the tracker, so
  a link that hasn't been acknowledged 10 minutes after the command went out
  is marked failed. One tracker per account and one account per tracker. An
  unconfirmed claim on an IMEI stops blocking other accounts after 30 minutes.
- **Listener.** `TrackerServer` is a TCP listener in the API (port 5004 by
  default) speaking Queclink's @Track text protocol: messages like
  `+RESP:GTFRI,<protocol version>,<IMEI>,...,<send time>,<count>$`. It answers
  heartbeats (`+ACK:GTHBD` → `+SACK:GTHBD,...$`), acknowledges reports
  (`+SACK:<count>$`), and matches command acknowledgements to queued commands
  by serial number.
- **Commands.** Trackers only take commands while connected, and a sleeping
  one may only connect every few minutes, so commands wait in `TrackerCommands`
  and go out the next time the tracker says anything.
- **Race mode.** While a tracker run is waiting on it (Pending or Active),
  the tracker is told to report every 5 seconds and not to sleep when it's
  still; once no run is (finished across the line, ended or cancelled in the
  app) it's put back to reporting every 5 minutes and sleeping. The server
  works this out from the runs themselves, whenever one starts or ends and on
  every message from the tracker, so however a run ends the tracker follows.
  A mode change that isn't acknowledged within a minute is sent again the next
  time the tracker says anything, up to 5 times, then marked failed.
  `GET /api/trackers/mine` reports it as `raceMode`: Off, Starting, On,
  Stopping or Failed.
  - A sleeping tracker only takes commands when it next checks in, so set the
    run up early enough for that (how often depends on its configuration).
- **Tracker runs.** A run is created with `trackingSource: "Tracker"` (needs a
  linked tracker). Its fixes go through `TrackerRuns`, which does on the server
  what the phone does in `useEventHost`: projects each fix onto the course
  (`RouteGeometry`, a port of the app's `routeGeometry.ts`), keeps distance from
  going backwards, works out current pace over the last mile and average pace
  since the start, and starts and finishes the run at the 10 m lines (the
  finish only once 98% of the course is covered). The results are stored as
  ordinary `EventLocations` and broadcast as `LocationUpdate` / `StatusUpdate`,
  so spectators, splits, replay and records work unchanged. The phone's own
  location posts are ignored for these runs.
  - Fixes are a few seconds apart, enough to step right over a 10 m circle, so
    the stretch between two fixes is checked and the crossing time is
    interpolated rather than taken from whichever fix landed inside.
  - Buffered `+BUFF` fixes, sent once signal is back, are slotted into place
    and the run is worked out again from the earliest one, including a start
    line crossed while the tracker had no signal. Spectators get
    `LocationsBackfilled` and fetch the track again.
  - Fixes from before the run was set up, after the finish, with no accuracy
    (HDOP 0: the tracker repeating its last known position) or stamped more
    than 2 minutes in the future are ignored.
  - Like the phone, a tracker run starts when the tracker first comes within
    10 m of the start line, so a runner waiting right on the line starts early.
    Starting it by hand from the app works the same as for a phone run.

## Before it can go live

- **Check every command against the GL30MG's own "@Track Air Interface
  Protocol" document** (Queclink provides it through distributors). The
  templates in `TrackerOptions` follow the published GL300-family protocol and
  can be changed in configuration (`Trackers:Commands:*`) without a rebuild.
  Also check where the GL30MG puts battery percentage in its reports.
  - Race mode is the least certain: `AT+GTFRI` (fixed time reports every
    `{interval}` seconds) and `AT+GTNMD` (non-movement detection, i.e. sleeping
    when still) are GL300 commands, and the GL30MG may use different ones or
    different fields for the same thing. `Trackers:Commands:RaceMode` and
    `Trackers:Commands:Normal` each take a list of commands, which replaces the
    defaults; `Trackers:RaceReportIntervalSeconds` and
    `Trackers:NormalReportIntervalSeconds` fill in `{interval}`.
- **Test with a real device.** The parser finds fixes by their shape (accuracy,
  speed, heading, altitude, longitude, latitude, 14-digit UTC time), which is
  common to Queclink models, but a real GL30MG capture should be added as a test.
- **Network.** `docker-compose.prod.yml` publishes port 5004. Forward it on the
  router too. The protocol is plain TCP, not TLS.

## Setting up a tracker (one time, with Queclink's config tool or SMS)

1. SIM with an LTE-M data plan, and the APN set (`AT+GTBSI`).
2. Point it at the server: host `runscopeapi.stablesea.net`, port 5004, TCP
   (`AT+GTSRI`). Long-connection mode keeps commands near-instant; short
   connections save battery but commands wait for the next check-in.
3. Change the default command password. It's what proves the tracker is yours.

## Still to build

1. **App.** Choose Phone or Tracker when starting a run (the phone's GPS is
   ignored for tracker runs). The host screen shows the tracker's status
   (race mode from `raceMode`, last fix, battery) instead of the phone's GPS.

## Testing without hardware

`tools/tracker-sim/sim.cjs` pretends to be a tracker: it reports positions over
TCP in the @Track format and acknowledges commands only with its password,
like the real thing. `node tools/tracker-sim/sim.cjs <imei> <password>` runs one
against a local API; it also works as a module for scripted tests (its
`report(fixes, { prefix: '+BUFF' })` sends held-back fixes, and with
`deaf = true` it takes commands without acknowledging them, like a tracker
out of signal).
