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

## Messages, add-in to Manager

| type | when | fields |
|---|---|---|
| `register` | once per connection | `sessionId`, `launchId`, `pid`, `port`, `baseUrl`, `token`, `project`, `mdb`, `module`, `user`, `e3dVersion`, `graphical`, `writable`, `addinVersion`, `enabled` |
| `heartbeat` | every 5 s | `sessionId` |
| `update` | the module, MDB, read-only mode or HTTP listener changed, or an `enable`/`disable` failed | `sessionId`, `module`, `mdb`, `writable`, `enabled`, `port`, `baseUrl`, `error` |
| `bye` | the add-in unloads; `HostConfig.Stop()` when the add-in is not resident | `sessionId` |

- `sessionId`: a new GUID string per E3D process when the add-in is resident (see below), else per listener start.
- `enabled`: whether the HTTP listener is on. While it is off, `port` is 0 and `baseUrl` null. Missing (an older
  add-in) means on in `register` and "no change" in `update`.
- `error` in `update`: why the last `enable`/`disable` could not be done, else null.
- `launchId`: the value of the `NEXUS_LAUNCH_ID` environment variable of the E3D process, or null. The Manager
  sets it when it launches E3D (phase 2) and uses it to match the registration to its launch request.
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
| `enable` / `disable` | the user switches Nexus on or off in that session | `sessionId` |

`enable` and `disable` start and stop the HTTP listener of an open E3D; the add-in answers with an `update`. They
never change the read-only mode.

The add-in does not depend on any answer: it never blocks E3D waiting for the Manager.

## Liveness

- The Manager drops a session when its pipe closes, when `bye` arrives, when its `pid` no longer exists, or
  when no message arrived for 15 s.
- When the Manager is not running, the add-in keeps working as before (HTTP only). It retries the
  connection every 10 s in the background, so a Manager started later still learns about the session.

## Resident add-in

When E3D loads the add-in itself (it is listed in a `<Module>*Addins.xml`, see `scripts/register-addin.ps1`), a
graphical session registers a few seconds after the module opens and stays registered with Nexus on or off, so the
Manager can list it and switch it. When the DLL is only imported by a PML macro, the session exists for the Manager
while the listener runs, as in phase 1. A headless (TTY) session is always of this second kind.

## Ports and autostart (add-in)

- Port: `NEXUS_PORT` when set (as today). Otherwise the add-in asks the OS for a free loopback port and binds
  `http://localhost:<port>/`; if the bind fails it tries another free port (up to 5 attempts).
- Autostart: the add-in already starts the listener on load when `NEXUS_PORT` is set. It now also starts it on
  load when the Manager pipe exists at that moment (`NEXUS_AUTOSTART=0` turns both off). With no Manager and no
  `NEXUS_PORT`, Nexus stays off until the Manager (`enable`), the PML panel or a macro starts it.
- `SetPrefix` followed by `Start` on a gateway that is already running on another address moves it there.
- Read-only stays the default. Nothing in this protocol can make a session writable.
