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

## Before it can go live

- **Check every command against the GL30MG's own "@Track Air Interface
  Protocol" document** (Queclink provides it through distributors). The
  templates in `TrackerOptions` follow the published GL300-family protocol and
  can be changed in configuration (`Trackers:Commands:*`) without a rebuild.
  Also check where the GL30MG puts battery percentage in its reports.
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

1. **Server-side run tracking.** The phone currently snaps GPS to the route,
   detects the start and finish lines, and works out pace. For tracker runs
   the server has to do the same with the tracker's fixes, including buffered
   (`+BUFF`) reports that arrive late and out of order.
2. **Race mode.** Starting a tracker run queues commands for frequent reports
   and no sleeping; ending it puts the tracker back into power saving.
3. **App.** Choose Phone or Tracker when starting a run (the phone's GPS is
   ignored for tracker runs). The host screen shows the tracker's status
   (race mode confirmed, last fix, battery) instead of the phone's GPS.

## Testing without hardware

`tools/tracker-sim/sim.cjs` pretends to be a tracker: it reports positions over
TCP in the @Track format and acknowledges commands only with its password,
like the real thing. `node tools/tracker-sim/sim.cjs <imei> <password>` runs one
against a local API; it also works as a module for scripted tests.
