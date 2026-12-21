# Nexus Manager: session registration protocol (phase 1)

The Nexus Manager (`manager/`) is one local process per Windows user. Every Nexus add-in running inside an
E3D process (graphical or TTY, started by hand or by the Manager) registers with it, so the Manager always
knows which sessions exist, on which port, in which module and MDB. Claude talks MCP to the Manager only;
the Manager forwards each call over HTTP to the add-in of the chosen session.

```
Claude Code --MCP stdio--> Nexus Manager --HTTP--> add-in (one per E3D, own port)
                                ^                        |
                                +---- named pipe --------+  register / heartbeat / update / bye
```

## Transport

- Named pipe `nexus-manager` (`\\.\pipe\nexus-manager` on Windows; .NET `NamedPipeServerStream("nexus-manager")`
  / `NamedPipeClientStream(".", "nexus-manager")`). Override the name with `NEXUS_MANAGER_PIPE` on both sides
  (tests use a random name).
- One pipe connection per add-in, kept open for the life of the session. Messages are UTF-8 JSON, one object
  per line (`\n`), camelCase property names. Unknown properties are ignored on both sides.
- The pipe is created for the current user only. The Manager accepts several clients at once.
- Neither side may stop reading to write, and no write may be made while holding a lock another reader or the E3D
  interface thread needs. On Windows a pipe write completes only when the other side reads (always so with no
  buffer), so two peers writing to each other while neither reads deadlock: this froze E3D after a few
  enable/disable from the Manager window and hung the net48 test run. Both sides therefore queue their lines (in
  order) for one writer per connection and keep reading meanwhile; the Manager creates its server pipes
  (registration and `-ctl`) with 64 KiB in/out buffers. A peer that does not read only delays the other side's
  lines: the add-in drops heartbeats past 256 waiting lines and reconnects (a new `register`) past 1024; a failed
  write ends the connection on either side.

## Messages, add-in to Manager

| type | when | fields |
|---|---|---|
| `register` | once, right after the HTTP listener started | `sessionId`, `launchId`, `pid`, `port`, `baseUrl`, `token`, `project`, `mdb`, `module`, `user`, `e3dVersion`, `graphical`, `writable`, `addinVersion` |
| `heartbeat` | every 5 s | `sessionId` |
| `update` | the module, MDB or read-only mode changed | `sessionId`, `module`, `mdb`, `writable` |
| `bye` | `HostConfig.Stop()` or the add-in unloads | `sessionId` |

- `sessionId`: a new GUID string per HTTP listener start.
- `launchId`: the value of the `NEXUS_LAUNCH_ID` environment variable of the E3D process, or null. The Manager
  sets it when it launches E3D (README, "Launching sessions") and uses it to match the registration to its launch
  request: a launch is ready once a session with its launchId is in the requested module with `enabled: true`, and
  only sessions whose launchId the Manager launched can be stopped from it.
- `token`: the value the add-in expects in the `X-Nexus-Token` header (its `NEXUS_TOKEN`), or null when none.
- `project`, `mdb`, `module`, `user`, `e3dVersion`: as `GET /api/Session/Info` reports them; null when unknown.
- `graphical`: true when the add-in captured a UI context (`AvevaGate.Mode == "ui-thread"`).

Clarifications from the add-in implementation (no change to the contract above):

- After a reconnect the add-in sends `register` again with the same `sessionId` (one per listener start, not per
  pipe connection). The Manager must treat it as the same session.
- When the add-in could not read E3D at registration (busy gate), `project`/`mdb`/`module`/`user`/`e3dVersion` are
  null and an `update` follows once they can be read. `update` also follows a `HostConfig.SetWritable`.
- `baseUrl` is always callable from the same machine: a `+`/`*` prefix (the `NEXUS_PORT` autostart binds
  `http://+:<port>/`) is reported as `http://localhost:<port>/`.
- The C# message classes are in `src/Nexus.Contracts` (namespace `Nexus.Contracts`): `RegisterMessage`,
  `HeartbeatMessage`, `UpdateMessage`, `ByeMessage`, `AckMessage`, `ErrorMessage`, all deriving from
  `ManagerMessage` (`Type`), plus the constants in `ManagerProtocol` and `ManagerMessageTypes`.

## Messages, Manager to add-in

| type | when | fields |
|---|---|---|
| `ack` | answer to `register` | `sessionId` |
| `error` | a message was rejected | `message` |

The add-in does not depend on any answer: it never blocks E3D waiting for the Manager.

## Liveness

- The Manager drops a session when its pipe closes, when `bye` arrives, when its `pid` no longer exists, or
  when no message arrived for 15 s.
- When the Manager is not running, the add-in keeps working as before (HTTP only). It retries the
  connection every 10 s in the background, so a Manager started later still learns about the session.

## Ports and autostart (add-in)

- Port: `NEXUS_PORT` when set (as today). Otherwise the add-in asks the OS for a free loopback port and binds
  `http://localhost:<port>/`; if the bind fails it tries another free port (up to 5 attempts).
- Autostart: the add-in already starts the listener on load when `NEXUS_PORT` is set. It now also starts it on
  load when the Manager pipe exists at that moment (`NEXUS_AUTOSTART=0` turns both off). With no Manager and no
  `NEXUS_PORT`, nothing changes: Nexus is started from the PML panel or macro as before.
- Read-only stays the default. Nothing in this protocol can make a session writable.

## Version 2: presence, remote enable/disable and live mode (Manager window)

Goal: the Manager window lists every E3D that has the add-in loaded, and the person turns Nexus on or off and
switches read-only / edit for each one, live, without restarting E3D.

### Presence before the HTTP listener

- The add-in connects to the Manager **when it loads in E3D** (add-in `Start`), not only when the HTTP listener
  starts, whenever the Manager pipe exists or appears later (same 10 s retry). `NEXUS_AUTOSTART=0` still turns
  all of this off.
- `register` gains `enabled` (bool): true while the HTTP listener runs. While false, `port`, `baseUrl` and
  `token` are null. The Manager accepts a register with no port when `enabled` is false.
- `update` gains `enabled`, `port`, `baseUrl`, `token` so a later start/stop of the listener is reported
  (fields present only when they changed, as before: null means "unchanged" except where `enabled` is false).
- Loading the add-in with the Manager present no longer starts the HTTP listener by itself: Nexus stays **off**
  until the person turns it on from the Manager window (or the PML panel / macro as before). `NEXUS_PORT` set
  keeps the old behaviour (listener on at load). Per-project "turn on automatically" is a Manager setting
  (`autoEnable`, default false) that sends `enable` right after the register.

### Commands, Manager to add-in

```
{"type":"command","id":"<guid>","command":"enable"}
{"type":"command","id":"<guid>","command":"disable"}
{"type":"command","id":"<guid>","command":"setWritable","writable":true}
{"type":"command","id":"<guid>","command":"panelLink"}
```

Answer, add-in to Manager: `{"type":"result","id":"<guid>","ok":true,"message":null,"url":null}` (then an
`update` with the new state when it changed).

- `enable`: starts the HTTP listener on a free port (same as `HostConfig.Start()`), read-only.
- `disable`: stops it (same as `HostConfig.Stop()`: permissions and panel cookies are cleared).
- `setWritable`: `HostConfig.SetWritable(...)`. Becoming writable keeps every existing rule
  (`HostConfigGuard.EnsureCanBecomeWritable`: refused while a violation is unacknowledged, refused during a
  run); a refusal is `ok:false` with the reason. Per-database permissions still come from the add-in's guard.
- `panelLink`: returns in `url` a one-time link to the add-in's own permissions panel
  (`/panel?nonce=...`, valid 60 s), so the Manager window can open it for that session.
- Commands that touch E3D run on E3D's interface thread: the add-in captures the UI synchronization context
  when it loads (graphical sessions) and posts the command there; in a headless session it runs on the pipe
  thread. A command runs on the connection's command worker, never on the pipe reader, which keeps reading while it
  runs; after 30 s it answers `ok:false`.
- Only the Manager window sends `setWritable` / `enable` / `disable`, on a click by the person. They are not MCP
  tools: Claude can read which sessions are on, but cannot turn a session on or make it writable.

### Manager window

`nexus serve` also serves a local web page on `http://localhost:<NEXUS_MANAGER_UI_PORT, default 5090>/`.
`nexus ui` (starting `serve` in the background if no Manager is running) opens it in the default browser with a
one-time nonce (60 s) traded for an HttpOnly, SameSite=Strict cookie, as the add-in panel does. Without the
cookie every route answers 401. State-changing routes are POST and also require the header `X-Nexus-UI: 1`.

### v2 clarifications (add-in implementation)

Decisions the add-in took where the contract above leaves room (no change to the messages):

- `sessionId` is now one GUID per add-in load (per E3D process), not per listener start: the same across reconnects,
  listener stops and restarts. With presence, stopping the listener (`disable`, `HostConfig.Stop()`) sends `update`
  with `enabled: false`, never `bye`; `bye` is sent when the add-in unloads.
- Without presence (`NEXUS_AUTOSTART=0`), `HostConfig.Start()` from PML still registers (now with `enabled: true`) and
  `HostConfig.Stop()` still sends `bye`, as in phase 1.
- `RegisterMessage.Port` is `int?` (null while `enabled` is false); `token` is also null while Nexus is off.
- Every `update` the add-in sends carries the whole current state: `module`, `mdb`, `writable` (always present),
  `enabled`, and `port`/`baseUrl`/`token` (null when `enabled` is false). A null `module`/`mdb` means "not read".
- Commands are run one at a time, in arrival order, on a command worker of the pipe connection (the reader only
  queues them, so it goes on reading). The `result` always comes before the `update` it causes: while a command is
  queued or runs the add-in sends no other `update`. Commands still queued when the connection ends are not run.
- `enable` on a running listener and `disable` on a stopped one answer `ok: true` with no `update`. `enable` first
  sets read-only, then starts; `enable` and `disable` are refused (`ok: false`) during a Nexus run, like
  `HostConfig.Start/Stop` from a script.
- `panelLink` while Nexus is off answers `ok: false`. The link uses the callable base URL (`+`/`*` become `localhost`).
- `setWritable` without a boolean `writable`, an unknown `command`, an unreadable `command` line, or a handler that
  throws: `ok: false` with the reason in `message`; the connection stays up.
- Timeout (30 s): a command posted to the interface thread that has not started by then is dropped (it never runs
  later); one that already started finishes there, and the next `update` reports its effect.
- `graphical` in `register` is true when the add-in captured a UI context at load (or later in `HostConfig.Start`).
- C# classes: `CommandMessage` (`Id`, `Command`, `Writable` as `bool?`), `ResultMessage` (`Id`, `Ok`, `Message`,
  `Url`), `ManagerCommands` (`Enable`, `Disable`, `SetWritable`, `PanelLink`), `ManagerMessageTypes.Command` /
  `Result`, `ManagerProtocol.CommandTimeoutSeconds`; `RegisterMessage.Enabled`; `UpdateMessage.Enabled` (`bool?`),
  `Port` (`int?`), `BaseUrl`, `Token`.
