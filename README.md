# @oibus/opc-classic

A Windows-only npm package: a small .NET console app wrapping the OPC Classic .NET API and RCWs
of the OPC Foundation® (`OpcNetApi`/`OpcNetApi.Com`/`OpcComRcw`, DCOM interop for OPC Classic DA + HDA), plus the TypeScript driver (`src/index.ts`) that
spawns and talks to it. A standalone driver for talking to OPC Classic DA/HDA servers from Node.js
on Windows — no dependency on any other project.

Instead of installing a separate, long-running Windows Service to reach an OPC Classic server, the
calling process spawns this package's helper itself as a local child process on demand, talks to it
over a small stdio JSON protocol, and can stop it again once it's no longer needed.

## License & third-party notices

This repository's own source (`Program.cs`, `src/`) is licensed under the EUPL-1.2 — see
[LICENSE](LICENSE). The published Windows binaries additionally embed, unmodified and not covered
by the EUPL:

- the OPC Foundation's OPC Classic .NET API and RCWs (`OpcNetApi`, `OpcNetApi.Com`, `OpcComRcw`),
  built from the OPC Foundation's
  [OPC-Classic-CoreComponents](https://github.com/OPCF-Members/OPC-Classic-CoreComponents)
  repository (pinned as the `vendor/OPC-Classic-CoreComponents` git submodule) and licensed under
  the **OPC Foundation MIT License 1.00** (Copyright (c) 2005-2026, OPC Federation AISBL);
- the .NET runtime (self-contained publish), licensed under the **MIT License** (Copyright (c)
  .NET Foundation and Contributors), with its own third-party notices.

The full license texts are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), and the
`runtimes/win-x64/` folder ships them next to the executable.

The native **OPC Core Components** (proxy/stub DLLs, `OpcEnum`) are **not** included: install them
separately on the target machine with the OPC Foundation's signed installer (or the one your OPC
server vendor supplies).

This project is not affiliated with or endorsed by the OPC Foundation.

## Install

```bash
npm install @oibus/opc-classic
```

Windows only (`os: ["win32"]` in `package.json` — npm will refuse to install it on any other
platform). Requires the OPC Core Components to be installed on the machine (see above), and a real
OPC Classic DA or HDA server reachable via DCOM (a local simulator like
the free Matrikon OPC Simulation server, or a real industrial OPC server) to actually connect to —
this package is a client/driver, not a server.

```ts
import { OpcConnection } from '@oibus/opc-classic';

const connection = await OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da', { connectionTimeout: 120_000 });
const values = await connection.read('2024-01-01T00:00:00Z', '2024-01-02T00:00:00Z', ['Random.Int1'], { timeout: 60_000 });
await connection.disconnect();
```

## Timeouts

- `connectionTimeout` (ms) of `connect()`: DCOM can take more than one minute to give up on a machine
  that does not answer.
- `timeout` (ms) of `read()` and `browse()`: how long the server may take to answer **one** call, not the
  whole request. An HDA read of a long period makes one call per page, and a browse several per branch (100
  elements at a time, when each of them takes calls of its own): each answer starts the time again, so a long
  request goes on as long as the server answers.

Not set (or 0): no timeout. The driver adds 5 s for the helper itself (and `intervalReadDelay`, its pause
between two pages). `disconnect()` ends what the connection is still running after its current call to the
server, which gets 10 s to return.

A call that does not return cannot be interrupted: only the end of the process running it ends it. So
when a server does not answer in time, the driver gives up the connection (its next requests are
rejected with `"Not connected"`) and **retires** the helper process: the other connections it holds keep
working, new connections get a new process, and the old one is stopped with its last connection.

## Items in error

A server may fail some items of a read only: an unknown one, or one it cannot read any further. `read()` then
resolves with the values it has, and calls the `onItemErrors` option with the items in error. **Always give this
option**: without it, nothing tells that values are missing. To lose none of them, do not move past the period
read for the items in error.

```ts
const values = await connection.read(start, end, items, {
  onItemErrors: errors => errors.forEach(({ nodeId, error }) => console.error(`${nodeId}: ${error}`))
});
```

## DCOM security

A process that sets no security of its own gets the defaults of the machine (`dcomcnfg`): usually, the
account is only authenticated when connecting. The helper raises the authentication level to **packet
integrity** (each call is signed), or keeps the one of the machine when it is higher. It is the level Windows requires to activate a remote DCOM server since
its March 2023 updates (KB5004442). The impersonation level stays the one of the machine, and so do the accounts
allowed to call the helper back (the default access permissions of `dcomcnfg`).

A server that cannot authenticate the account running the helper (a machine that does not know this
account, reached anonymously) refuses signed calls. Set the `OIBUS_OPC_CLASSIC_DCOM_SECURITY` environment
variable to `machine` to keep the defaults of the machine.

## Framework: net11.0-windows

The helper targets `net11.0-windows` (.NET 11) and builds the OPC Foundation's `OpcNetApi`,
`OpcNetApi.Com` and `OpcComRcw` from source via `ProjectReference`s into the
`vendor/OPC-Classic-CoreComponents` submodule. Those multi-target up to `net10.0-windows`, which the
.NET 11 helper references as is.

The live testing described below against a Matrikon OPC Simulation server was done with an earlier
`net9.0-windows` build that used third-party NuGet repackagings (`Quick.OpcNetApi` & co.) of the
same OPC Foundation code; the TypeScript API and the stdio protocol are unchanged.

HDA needed one real fix along the way, found by testing, not by inspection: `Matrikon.OPCHDA.Automation`
(a *different* Matrikon product than the DA simulator) is registered as a 32-bit **in-process**
COM DLL (`InprocServer32`), which a 64-bit process cannot load directly — activation failed with
"Class not registered" until the same code was rebuilt as `win-x86`. That turned out to be a red
herring specific to that one Automation-wrapper product, though: the actual DA **simulation server**
(`Matrikon.OPC.Simulation`, `OPCSim.exe`) implements the HDA interfaces too, addressed via the
`opchda://` URL scheme instead of `opcda://` — connecting to `Matrikon.OPC.Simulation` in `hda` mode
works from a normal 64-bit process, with real historized reads confirmed live (raw values, and an
aggregate/resampling read that returned cleanly with no error, just no aggregated data for this
simulator's sparse test data — not a bug). Production OPC HDA servers are essentially always proper
out-of-process/remote DCOM servers, so the in-process-DLL bitness constraint found here is expected
to be rare in practice, not the default case. The package ships no 32-bit (`win-x86`) helper: the
helper's architecture follows Node's, and Node.js has no 32-bit Windows release since v23, so a
32-bit in-process COM server can't be loaded.

## Helper size and architecture

The helper is published self-contained (it embeds the .NET runtime, nothing to install) and as a
compressed single file (`EnableCompressionInSingleFile` in `OpcClassicWindows.csproj`): about 37 MB
instead of 71 MB, at the cost of decompressing its assemblies in memory each time it starts.

Only Windows x64 is supported (`runtimes/win-x64/`): on any other architecture (Windows on ARM
included), `connect()` fails with "Unsupported architecture for the OPC Classic Windows helper".

## Architecture

A single .NET helper process, spawned lazily on the first `connect()` call and stopped once the
last open connection disconnects, multiplexes any number of concurrent logical connections over one
stdio JSON protocol: each connection is tracked by a UUID `id`, and every request/response carries a
`requestId` so responses (which can legitimately arrive out of order across connections) get matched
back to the right caller. Commands on the same connection id are kept in strict arrival order via a
per-connection task chain on the .NET side, while commands on different connection ids run fully
concurrently. The process is drained (all in-flight work awaited, for 30 s at most) before it actually
exits, so a short-lived piped run can't lose a response to a race with stdin closing. If it exits
unexpectedly, every pending request is rejected with its exit code and the end of what it wrote to stderr.

Each connection gets its own real `Opc.Server` object on the .NET side — a
`ConcurrentDictionary<string, Opc.Server>` keyed by connection id — since different connections can
genuinely target different hosts, servers, or DA/HDA modes; there's no single object shared across
every connection.

**Connect is idempotent and self-healing on failure**: it skips `Connect()` if already connected,
lazily creates the server object on first call per id, and on any connect failure (a server that does
not give its status included) disposes the server and evicts it from the dictionary so the next attempt starts from a fresh DCOM activation
instead of retrying a dead COM object.

**No auto-connect on read/browse** — `read`/`browse` return `"Not connected"` if the id isn't in the
dictionary; a caller is expected to `connect()` explicitly first and to own its own reconnect policy
on failure, rather than relying on every read/browse silently reconnecting behind its back.

## Works inside a `pkg`-bundled application too

If the calling application is itself bundled into a single executable with
[`pkg`](https://github.com/vercel/pkg) or [`@yao-pkg/pkg`](https://github.com/yao-pkg/pkg),
`resolveOpcBinaryPath()` handles that automatically — but it's worth knowing why, since it's not
obvious and was only found by actually building and running a pkg-bundled test app against this
package, not by inspection.

Inside a pkg bundle, paths resolved relative to `__dirname` point into pkg's virtual snapshot
filesystem (something like `C:\snapshot\...`). Reading such a path with `fs` works fine — pkg patches
`fs` to understand it — but `child_process.spawn()` does not: the OS process-creation call needs a
real file on the real filesystem, and a snapshot path isn't one. Confirmed directly: spawning the
helper straight from its snapshot path fails with `ENOENT`, even though `fs.readFileSync` on that
exact path succeeds. So when `process.pkg` is set (pkg's own marker for "running inside a bundle"),
`resolveOpcBinaryPath()` copies the embedded binary out to
`<extract dir>/oibus-opc-classic/<content hash>/OIBusOpcClassicWindows.exe` first and returns that path
instead. The extract dir is the folder named by the `OIBUS_OPC_CLASSIC_EXTRACT_DIR` environment
variable, or else the local application data folder of the Windows account running the process
(`%LOCALAPPDATA%`), which other users cannot write to.

The folder is named after the helper's content: several applications on the same machine (two
separate Windows services, both using this package) share one extracted copy per helper version, an
already extracted copy is reused (Windows forbids replacing an executable while it runs), and a new
version goes to its own folder. A copy is written under a per-process temporary name and renamed into
place (atomic on the same volume), so that no process ever spawns a partially written file.

An extracted copy is only spawned once its SHA-256 matches the embedded helper. An altered copy is
replaced; when it cannot be replaced because another process runs it, the connection fails instead of
running it. Any other file found next to the helper is removed first, so that it
runs from a folder holding nothing else. When `OIBUS_OPC_CLASSIC_EXTRACT_DIR` is set, point it to a folder only the
service account can write to (for OIBus, a folder of its data folder, for instance).

The consuming application still needs to tell `pkg` to actually embed the helper in the first
place — it won't be picked up automatically. Add the `runtimes/win-x64` folder to the consuming
application's own `pkg.assets` in its `package.json`:

```json
"pkg": {
  "assets": ["node_modules/@oibus/opc-classic/runtimes/win-x64/**/*"]
}
```

## DA vs HDA

`mode` (`'da'` | `'hda'`) is a `connect`-time parameter — it picks `Opc.Da.Server` or `Opc.Hda.Server`
up front (`opcda://`/`opchda://` URL scheme). Read dispatch is a runtime type check
(`server is DAServer` / `is HDAServer`) rather than re-checking `mode`, since the connection's own
server object already carries that information.

- **DA read**: one synchronous `server.Read(items)` call — current/live values only, no paging (DA
  never returns a backlog).
- **HDA read**: includes a manual pagination loop — `server.ReadRaw`/`ReadProcessed` can report
  `ResultID.Hda.S_MOREDATA`, so the helper reads the next page from the last value of the item that is
  the furthest behind, leaves out of it the items already far ahead, skips the values an item has already
  given, releases items that are fully drained, and sleeps `intervalReadDelay` ms between pages (a
  deliberate pacing choice, not a bug) — until nothing has more data. Each value is returned once, and an
  item asked twice is read once. When a page is full of values with the same time, a page twice as long is
  asked; an item whose server does not give all the values it announces at a time is reported in error, and read
  further. A server that always announces more data is not one: the item ends when it gives nothing new. `aggregate`/`resampling` map to a 25-value aggregate ID / 7-value
  resample-interval-in-seconds table, with a `default: 0` fallback for anything unrecognized, so an
  invalid or missing value degrades to "raw"/"no resampling" rather than throwing.

**Browse** (flat or recursive node listing, for both DA and HDA) is included too, confirmed working
live, including recursive descent into branch nodes. `""` browses the root, and the `nodeId` of a returned node
browses its children: a node id is passed back as the server returned it (an HDA server may end its branch ids
with a delimiter of its own, such as Matrikon's `¥`). A DA branch the server returns in several pages is read in
full (`BrowseNext`). A node the server gives no id for is left out, since it can be neither read nor browsed.
A recursive browse gives the children of a branch once: where the branch is found again (under itself, or under
another one), it is listed without them (`hasChildren` stays true). A recursive browse of more than 200 levels fails,
and so does the browse of a branch whose server lists the same elements again and again.

An array value is returned as JSON (`[1.5,2.5]`).

## Protocol

Newline-delimited UTF-8 JSON on stdin/stdout (whatever the code page of the console), requests/responses
correlated by `requestId`. `ok` only ever
appears on `connect`/`disconnect`; `read`/`browse` carry no `ok` at all — `error`'s presence is the
only failure signal of the whole call, `values`/`nodes`' presence the only success signal. The items of a
`read` that failed on their own are in `itemErrors`, next to the values of the other ones.
A `disconnect` also ends the `read` or `browse` its connection is running, between two calls to the server.
While a `read` or a `browse` goes on, `"progress": true` is sent at most once per second: it is not the
response yet. A result larger than 256 MB is refused with an error.

```jsonc
{"requestId":"1","command":"connect","id":"<connection-uuid>","host":"localhost","serverName":"Matrikon.OPC.Simulation","mode":"da"}
{"requestId":"2","command":"read","id":"<connection-uuid>","startTime":"...","endTime":"...","items":["Random.Int1"]}
{"requestId":"3","command":"read","id":"<connection-uuid>","startTime":"...","endTime":"...","items":["Random.Int1"],"aggregate":"average","resampling":"1h","maxReadValues":3600,"intervalReadDelay":200}
{"requestId":"4","command":"browse","id":"<connection-uuid>","nodeId":"","recursive":false}
{"requestId":"5","command":"disconnect","id":"<connection-uuid>"}
```

Responses:

```jsonc
{"requestId":"1","ok":true,"serverInfo":{"vendorInfo":"Matrikon Inc ...","productVersion":"1.9.8629","serverState":"running"}}
{"requestId":"2","values":[{"nodeId":"Random.Int1","timestamp":"2024-01-01T00:00:00.000Z","value":"73","quality":"0xC0"}]}
{"requestId":"2","values":[],"itemErrors":[{"nodeId":"Random.Int1","error":"E_UNKNOWN_ITEM_NAME (0xC0040007)"}]}
{"requestId":"3","progress":true}
{"requestId":"4","nodes":[{"name":"Random","nodeId":"Random","isItem":false,"hasChildren":true,"nodes":[]}]}
{"requestId":"5","ok":true}
```

`items` on a `read` command is a flat list of exact OPC item ids — no name on the wire; a caller
already knows which identifier it asked for, so mapping a raw `nodeId` back to its own naming is a
plain lookup on its side (OPC Classic items are always exact references, never a wildcard mask).
`aggregate`/`resampling`/`maxReadValues`/`intervalReadDelay` only matter for an HDA connection — a DA
connection ignores them entirely. `serverInfo` (`{vendorInfo, productVersion, serverState}`, off the
server's own `GetStatus()`) is gathered once on `connect` and carried on every `OpcConnection`.

## Development

Requires Windows, the .NET 11 SDK, and the Node/npm versions pinned in `package.json`'s `devEngines`
field. They are not pinned in `engines`, which is published and checked when the package is installed: pnpm skips an
optional dependency whose `engines` do not match, so an exact pin there silently drops the package from an application
built with another Node version. The OPC Foundation's .NET API/RCW sources come from a git submodule, so clone with
submodules (or initialize them in an existing checkout):

```bash
git clone --recurse-submodules https://github.com/OptimistikSAS/oibus-opc-classic.git
git submodule update --init   # in an existing checkout
```

To move to a newer upstream revision, check out the wanted commit in
`vendor/OPC-Classic-CoreComponents` and commit the updated submodule pointer (Renovate also proposes
submodule updates).

```bash
npm install             # dev dependencies (typescript, tsx, @types/node)
npm run build           # tsc -> dist/index.js + dist/index.d.ts
npm test                 # runs src/**/*.spec.ts against a fake child process (no real OPC server needed)
dotnet build             # compiles the .NET helper for quick local testing (bin/Debug/net11.0-windows/...)
```

`dotnet build` is enough to iterate on the .NET side quickly, but its output isn't in the layout
`resolveOpcBinaryPath()` expects at runtime (`runtimes/win-x64/`). Two ways to bridge that:

- Point `resolveOpcBinaryPath()` at the `dotnet build` output directly, for fast iteration:
  ```bash
  $env:OIBUS_OPC_CLASSIC_WINDOWS_BINARY = "$(pwd)\bin\Debug\net11.0-windows\OIBusOpcClassicWindows.exe"
  ```
- Or build a real self-contained binary into `runtimes/win-x64/`, matching what a published install
  actually ships (see [Release](#release) below):
  ```bash
  npm run build:win-x64    # same as npm run build:runtimes
  ```

To exercise the helper directly without going through the TS layer at all, pipe newline-delimited
JSON commands at the built exe (see [Protocol](#protocol) above).

## Release

Releases are made from GitHub, without running or tagging anything on a computer. As in OIBus,
[release-please](https://github.com/googleapis/release-please) prepares the version and the changelog in a
**release pull request** (`.github/workflows/release-please.yml`). Merging it starts the **Publish** workflow
(`.github/workflows/publish.yml`), which publishes this version on npm, after an approval on GitHub and one on npm,
and creates a GitHub release holding the same package.

### Publish a version

1. **Merge the release pull request**, named `chore(main): release <version>`. It is opened, then updated, each
   time a `fix` or a `feat` is merged into `main`, and changes `package.json`, `package-lock.json` and
   `CHANGELOG.md`. Click **Approve workflows to run** in it to start the CI, then approve and merge it.
2. **Approve on GitHub**: a reviewer of the `npm` environment approves the `publish` job, which stages the
   version on npm.
3. **Approve on npm**: a maintainer approves the version with two-factor authentication, in the Staged Packages
   tab of npmjs.com. npm then scans it for malware: it can be installed after about 5 minutes, sometimes more.
4. **Nothing more to do**: once npm serves the package, the workflow creates the `v*` tag and the GitHub
   release, with the package and the changelog of the version.

The workflow can also be started by hand, to try again after a failure: in **Actions > Publish**, click **Run
workflow** on `main`. It publishes all that is on `main`, including what the changelog does not list yet.

Do not change the version, the changelog or the tags by hand: a change of `CHANGELOG.md` starts the workflow, which
refuses a version that already has a tag.

### Choose the version

The version is computed from the [Conventional Commits](https://www.conventionalcommits.org) merged since the last
release: a `fix` bumps the patch, a `feat` the minor, and a breaking change (`feat!`, `fix!`...) the major. Other
types (`ci`, `docs`, `chore`...) do not open a release pull request by themselves.

To choose it instead, run the workflow in **Actions > Release pull request** with the version, e.g. `1.1.0-beta.0`,
then merge the pull request before anything else: the next change merged into `main` brings back the computed
version. A pre-release version goes to the `next` dist-tag of npm instead of `latest`. After one, type the final
version in the same way. When nothing but the version changes, merge a commit with the footer
`Release-As: <version>` instead, since release-please needs a commit to release.

### When something goes wrong

| What happens                                    | What to do                                                                 |
| ----------------------------------------------- | -------------------------------------------------------------------------- |
| The version is already on npm                   | Merge the release pull request first: npm never accepts a version twice    |
| The tag already exists                          | Have an administrator delete it if it was created by mistake               |
| No release pull request is opened               | Check that a `fix` or a `feat` was merged, and that the last one is published |
| `publish` cannot authenticate on npm            | Compare the trusted publisher with the settings below                      |
| `github-release` stops after waiting one hour   | Approve the version on npm, then re-run this job within 7 days             |
| npm blocks the version after its scan           | Appeal from the notification of npm: no tag or release is created          |
| The staged version must not be released         | Reject it on npm, cancel the workflow, merge the fix and start it by hand  |
| A faulty version has been released              | Deprecate it with `npm deprecate`, and publish a fixed one                 |

### Settings it relies on

On GitHub, in the settings of the repository:

- **Environments > `npm`**: required reviewers, deployments from the `main` branch only, no bypass for the
  administrators.
- **Rules**: `main` only changes through a reviewed pull request that passes the CI, and a `v*` tag cannot be
  moved or deleted. The workflow has to be allowed to create these tags.
- **Actions > General**: read-only workflow token by default, and GitHub Actions allowed to create pull requests,
  for the release pull request.

On npmjs.com, in the settings of the package:

- **Trusted publisher**: GitHub Actions, repository `OptimistikSAS/oibus-opc-classic`, workflow `publish.yml`,
  environment `npm`, allowed to stage a version but not to publish it directly. The environment and the
  allowed actions can be edited. Another repository or workflow file needs a new publisher, which expires when
  it has not published within 2 days: create it right before a release.
- **Publishing access**: two-factor authentication required, and tokens that bypass it disallowed.

In the settings of the `oibus` organization, two-factor authentication is enforced for its members.

### How the workflow is built

It has three jobs, so that nothing installed from npm ever runs with the right to publish:

- `build`, on a Windows runner, with read access only:
  1. `npm run build:runtimes` — runs `build:win-x64` (a plain `dotnet publish -r win-x64
     --self-contained -p:PublishSingleFile=true -o runtimes/win-x64`), so the same command can be run
     locally to reproduce exactly what CI ships.
  2. `npm run build` (the TypeScript side), then the unit tests.
  3. `npm pack`: the tarball is handed over to the next jobs.
- `publish`, which holds the OIDC token of npm Trusted Publishing: it installs nothing, and only runs
  `npm stage publish` on this tarball (scoped public package — `publishConfig.access` in `package.json`
  is already set to `"public"`).
- `github-release`, with the right to write to the repository: it checks that npm serves this very tarball,
  then creates the tag and the release.

The actions are pinned to a commit: a tag can be moved.

`dist/` and `runtimes/` are gitignored (built fresh by CI at publish time, never committed).
