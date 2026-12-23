import { ChildProcessWithoutNullStreams, spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';

const EXTRACT_DIR_ENV = 'OIBUS_OPC_CLASSIC_EXTRACT_DIR';
// Kept in the error raised when the helper exits unexpectedly (the .NET runtime reports crashes there)
const MAX_STDERR_LENGTH = 4096;
/** Longest line read from the helper, in bytes. It answers with an error rather than sending one that long. */
const MAX_LINE_LENGTH = 500_000_000;
/** How long the helper may take to close a connection, in ms: past it, what the connection was running is not waited for */
const DISCONNECT_TIMEOUT = 10_000;
/** How long the helper itself may add to the time the OPC server takes to answer, in ms */
const ANSWER_MARGIN = 5_000;
/** The pause of the helper between two pages of an HDA read when `intervalReadDelay` is not set, in ms */
const DEFAULT_INTERVAL_READ_DELAY = 200;
/** Longest delay of a timer, in ms: a longer one would fire at once */
const MAX_TIMER_DELAY = 2_147_483_647;

export type OpcMode = 'da' | 'hda';

/** {vendorInfo, productVersion, serverState} off the OPC server's own GetStatus() call, gathered once on connect. */
export interface OpcServerInfo {
  vendorInfo: string;
  productVersion: string;
  serverState: string;
}

/**
 * One raw value out of a DA `Read()` or an HDA `ReadRaw()`/`ReadProcessed()` page, JSON-serialized
 * as-is — turning this into whatever shape a consuming application wants, and tracking the max
 * instant seen, is the caller's job; this package only reports what the OPC server returned.
 *
 * `nodeId` is always the exact OPC item id the read was issued for (never a mask/wildcard — OPC
 * Classic items are always exact references), so mapping it back to whatever identifier a caller
 * used to request it is a plain lookup.
 */
export interface OpcRawValue {
  nodeId: string;
  timestamp: string;
  value: string;
  quality: string;
}

export interface OpcConnectOptions {
  /** Time to connect to the server, in ms. Not set or 0: no timeout. DCOM can take more than one minute to give up. */
  connectionTimeout?: number;
}

/**
 * A DCOM call cannot be cancelled: a connection whose request timed out is unusable — disconnect it and open a new one.
 */
export interface OpcRequestOptions {
  /**
   * Time the server may take to answer, in ms: each time, for a request made of several calls (each page of an HDA read,
   * each part of a browse), whatever the time of the whole request. Not set or 0: no timeout.
   */
  timeout?: number;
}

/** An item the server could not read, or not entirely */
export interface OpcItemError {
  nodeId: string;
  error: string;
}

/** Except for `timeout` and `onItemErrors`, HDA-only parameters for `read()` — ignored entirely by the helper for a DA connection. */
export interface OpcHdaReadOptions extends OpcRequestOptions {
  /**
   * Called before `read()` resolves when some items failed, with the error of each of them. `read()` resolves with the values
   * it has either way, those read from a failed item before its error included: without this option, nothing tells that
   * values are missing.
   */
  onItemErrors?: (errors: Array<OpcItemError>) => void;
  aggregate?: string;
  resampling?: string;
  maxReadValues?: number;
  intervalReadDelay?: number;
}

export interface OpcNode {
  name: string;
  nodeId: string;
  isItem: boolean;
  hasChildren: boolean;
  nodes: Array<OpcNode>;
}

/**
 * `ok` only ever appears on `connect`/`disconnect` responses. `read`/`browse` carry no `ok` at all —
 * `error`'s presence is the only failure signal of the whole call. The items of a `read` that failed on their own are in
 * `itemErrors`, next to the values of the other ones.
 */
interface OpcResponse {
  requestId?: string;
  ok?: boolean;
  error?: string;
  /** Not an answer yet: the command goes on, and the server answers it */
  progress?: boolean;
  serverInfo?: OpcServerInfo;
  values?: Array<OpcRawValue>;
  itemErrors?: Array<OpcItemError>;
  nodes?: Array<OpcNode>;
}

// Only an x64 helper is shipped: Node.js has no 32-bit Windows release since v23, and Windows on ARM (arm64) is
// not supported.
const ARCH_FOLDERS: Partial<Record<NodeJS.Architecture, string>> = {
  x64: 'win-x64'
};

/**
 * Resolves the bundled OIBusOpcClassicWindows helper binary for the current architecture.
 * Overridable via OIBUS_OPC_CLASSIC_WINDOWS_BINARY (used by this package's own tests, and by anyone
 * running a custom build during development).
 *
 * When the calling application is itself bundled with `pkg` (or `@yao-pkg/pkg`), `__dirname`-relative
 * paths resolve inside pkg's virtual snapshot filesystem (something like `C:\snapshot\...`) — `fs`
 * reads from that path work fine (pkg patches `fs` to understand it), but `child_process.spawn()`
 * cannot: the OS process-creation call needs a real file on the real filesystem, and a snapshot path
 * isn't one (confirmed directly: spawning straight from the snapshot path fails with `ENOENT`, even
 * though the same path reads fine via `fs.readFileSync`). So under `pkg` specifically (detected via
 * the `process.pkg` flag `pkg` sets on the running process — a no-op check outside of a pkg bundle),
 * the binary is copied out to a real file and spawned from there instead (see `extractFromPkgSnapshotIfNeeded`), into
 * the folder named by OIBUS_OPC_CLASSIC_EXTRACT_DIR, or else the local application data folder of the Windows account
 * running the process.
 */
export function resolveOpcBinaryPath(): string {
  const override = process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY;
  if (override) {
    return override;
  }
  const archFolder = ARCH_FOLDERS[process.arch];
  if (!archFolder) {
    throw new Error(`Unsupported architecture for the OPC Classic Windows helper: ${process.arch}`);
  }
  const bundledPath = path.join(__dirname, '..', 'runtimes', archFolder, 'OIBusOpcClassicWindows.exe');
  return extractFromPkgSnapshotIfNeeded(bundledPath, process.env[EXTRACT_DIR_ENV] || defaultExtractDir());
}

/**
 * Where the helper is extracted by default: a folder of the Windows account running the process, that other users cannot
 * write to.
 */
function defaultExtractDir(): string {
  return process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
}

function sha256(content: Buffer): string {
  return crypto.createHash('sha256').update(content).digest('hex');
}

/** Whether the file exists with exactly this SHA-256 */
function hasHash(filePath: string, hash: string): boolean {
  try {
    return sha256(fs.readFileSync(filePath)) === hash;
  } catch {
    return false;
  }
}

/**
 * Removes whatever is next to the extracted helper, except the copy another process may be writing: the helper
 * runs from a folder holding nothing else. Throws when something cannot be removed.
 */
function removeForeignFiles(extractedPath: string): void {
  const folder = path.dirname(extractedPath);
  const name = path.basename(extractedPath).toLowerCase();
  for (const entry of fs.readdirSync(folder)) {
    const entryName = entry.toLowerCase();
    if (entryName !== name && !(entryName.startsWith(`${name}.`) && /^\d+\.tmp$/.test(entryName.slice(name.length + 1)))) {
      fs.rmSync(path.join(folder, entry), { recursive: true, force: true });
    }
  }
}

/**
 * Outside of a pkg bundle, returns the bundled path unchanged. Inside one (`process.pkg` is set), copies the binary
 * out of the snapshot to `<extractDir>/oibus-opc-classic/<content hash>/` and returns that path.
 *
 * The folder is named after the binary's content, so that several applications on the same machine (two OIBus
 * services, for instance) share one extracted copy per helper version: Windows forbids replacing an executable while
 * it runs, so an already extracted copy is reused, and a new version goes to its own folder. A copy is written to a
 * per-process temporary name first and then renamed into place (atomic on the same volume), so that no process ever
 * spawns a partially written file; when another process won the race, its copy is used.
 *
 * An extracted copy is only ever spawned after its SHA-256 was checked against the bundled binary: a copy that was
 * altered in the extraction folder (which may be writable by other users, as a temporary folder can be) is replaced, and
 * when it cannot be replaced (another process runs it), an error is thrown instead of running it. Any other file found
 * next to it is removed.
 *
 * Exported for this package's own tests — not part of the public API.
 */
export function extractFromPkgSnapshotIfNeeded(bundledPath: string, extractDir: string = defaultExtractDir()): string {
  if (!('pkg' in process)) {
    return bundledPath;
  }
  const content = fs.readFileSync(bundledPath);
  const hash = sha256(content);
  const extractedPath = path.join(extractDir, 'oibus-opc-classic', hash.slice(0, 16), path.basename(bundledPath));
  if (hasHash(extractedPath, hash)) {
    removeForeignFiles(extractedPath);
    return extractedPath;
  }
  fs.mkdirSync(path.dirname(extractedPath), { recursive: true });
  const tempPath = `${extractedPath}.${process.pid}.tmp`;
  fs.writeFileSync(tempPath, content);
  try {
    fs.renameSync(tempPath, extractedPath);
  } catch (error) {
    fs.rmSync(tempPath, { force: true });
    // Another process extracted (and may already run) the same binary in the meantime: its copy is used, once checked
    if (!fs.existsSync(extractedPath)) {
      throw error;
    }
  }
  if (!hasHash(extractedPath, hash)) {
    throw new Error(`The extracted OPC Classic helper ${extractedPath} does not match the bundled one (SHA-256 mismatch): it was not run`);
  }
  removeForeignFiles(extractedPath);
  return extractedPath;
}

/** Splits the output of the helper into lines. `node:readline` throws, where nothing can catch it, on a line too long for a string. */
class LineSplitter {
  private chunks: Array<Buffer> = [];
  private length = 0;

  /** The lines this chunk completes. Throws when a line is longer than `MAX_LINE_LENGTH`. */
  push(chunk: Buffer): Array<string> {
    const lines: Array<string> = [];
    let start = 0;
    for (let end = chunk.indexOf(0x0a); end !== -1; end = chunk.indexOf(0x0a, start)) {
      this.append(chunk.subarray(start, end));
      lines.push(Buffer.concat(this.chunks, this.length).toString('utf8'));
      this.chunks = [];
      this.length = 0;
      start = end + 1;
    }
    this.append(chunk.subarray(start));
    return lines;
  }

  private append(chunk: Buffer): void {
    this.length += chunk.length;
    if (this.length > MAX_LINE_LENGTH) {
      throw new Error(`line longer than ${MAX_LINE_LENGTH} bytes`);
    }
    this.chunks.push(chunk);
  }
}

/** How long the helper may take to answer a command before its connection is given up, and the error it then fails with */
export interface AnswerLimit {
  delay: number;
  message: string;
  /** Also counts the time the command waits for the previous ones of its connection, instead of starting once they are done */
  immediate?: boolean;
}

interface PendingRequest {
  id: string;
  limit?: AnswerLimit;
  timer?: NodeJS.Timeout;
  resolve: (response: OpcResponse) => void;
  reject: (error: Error) => void;
}

/**
 * Manages exactly one OIBusOpcClassicWindows child process and multiplexes any number of concurrent
 * logical connections over it via a per-connection `id` and a per-request `requestId` for response
 * correlation — responses can legitimately arrive out of order across connections, so a bare
 * request/response queue isn't enough. `spawnFn` is injectable so tests can supply a fake child
 * process instead of spawning the real binary.
 *
 * Each connection gets its own real `Opc.Server` on the .NET side — different connections can
 * genuinely target different hosts/servers/modes — but the bridge itself doesn't need to know that;
 * it just ships commands tagged with an id and matches responses by requestId.
 *
 * A call that does not return cannot be interrupted: it ends with the process running it. Its connection is then given
 * up, and the bridge retired: new connections use another process, and this one is stopped once its other connections,
 * which still work, are closed (see `acquireBridge()` and `releaseBridge()`).
 */
export class OpcBridge {
  private child: ChildProcessWithoutNullStreams | null = null;
  private readonly pending = new Map<string, PendingRequest>();
  private readonly abandonedIds = new Set<string>();
  private nextRequestId = 1;
  private startupError: Error | null = null;
  private stderr = '';

  constructor(
    private readonly binaryPath?: string,
    private readonly spawnFn: typeof spawn = spawn
  ) {}

  /** Number of connections using this bridge */
  references = 0;
  /** Whether a call that nothing can end is still running in the process: no new connection may use it */
  retired = false;

  get isRunning(): boolean {
    return this.child !== null;
  }

  /** Sends a command of the connection `command.id`. Past its limit, if any, the connection is given up (see `abandon()`). */
  send(command: Record<string, unknown>, limit?: AnswerLimit): Promise<OpcResponse> {
    const id = String(command.id);
    if (this.abandonedIds.has(id)) {
      return Promise.reject(new Error('Not connected'));
    }
    this.ensureStarted();
    if (this.startupError) {
      return Promise.reject(this.startupError);
    }
    const child = this.child!;
    const requestId = String(this.nextRequestId++);
    return new Promise<OpcResponse>((resolve, reject) => {
      const line = JSON.stringify({ ...command, requestId });
      const request: PendingRequest = { id, limit, resolve, reject };
      this.pending.set(requestId, request);
      if (limit?.immediate) {
        this.startTimer(request);
      } else {
        this.startNextTimer(id);
      }
      child.stdin.write(`${line}\n`);
    });
  }

  stop(): void {
    if (this.child) {
      this.child.kill();
      this.child = null;
    }
    this.failAll(new Error('OPC Classic helper process was stopped'));
  }

  /** The helper runs the commands of a connection one after the other: the time of a command starts once it is the first one left */
  private startNextTimer(id: string): void {
    for (const request of this.pending.values()) {
      if (request.id === id) {
        this.startTimer(request);
        return;
      }
    }
  }

  private startTimer(request: PendingRequest): void {
    const { id, limit } = request;
    if (limit && !request.timer) {
      request.timer = setTimeout(() => this.abandon(id, new Error(limit.message)), Math.min(limit.delay, MAX_TIMER_DELAY));
    }
  }

  /** Gives up a connection whose command does not return: fails its pending requests, and retires the bridge */
  private abandon(id: string, error: Error): void {
    this.retired = true;
    this.abandonedIds.add(id);
    // Closes the connection should the command end after all. Sent without `requestId`: nothing waits for the answer.
    this.child?.stdin.write(`${JSON.stringify({ command: 'disconnect', id })}\n`);
    for (const [requestId, request] of this.pending) {
      if (request.id === id) {
        this.pending.delete(requestId);
        clearTimeout(request.timer);
        request.reject(error);
      }
    }
  }

  private ensureStarted(): void {
    if (this.child) {
      return;
    }
    this.startupError = null;
    this.stderr = '';
    // Resolved before each start: an extracted copy may have been altered since the previous one
    const child = this.spawnFn(this.binaryPath ?? resolveOpcBinaryPath(), [], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    this.child = child;

    const splitter = new LineSplitter();
    child.stdout.on('data', (chunk: Buffer) => {
      if (this.child !== child) {
        return;
      }
      let lines: Array<string>;
      try {
        lines = splitter.push(chunk);
      } catch (error) {
        // Nothing tells the end of this answer from the next one: the process is replaced
        this.child = null;
        child.kill();
        this.failAll(new Error(`OPC Classic helper sent an answer that cannot be read: ${(error as Error).message}`));
        return;
      }
      for (const line of lines) {
        this.handleLine(line);
      }
    });
    // Without a listener, an error of these streams (writing to a helper that just exited, for instance) would crash the
    // whole application. The helper can't be used any more: its exit, handled below, fails the pending requests.
    for (const stream of [child.stdin, child.stdout, child.stderr]) {
      stream.on('error', () => child.kill());
    }
    // Always consumed, so that the helper never blocks on a full stderr pipe
    child.stderr.on('data', (chunk: Buffer) => {
      this.stderr = (this.stderr + chunk.toString()).slice(-MAX_STDERR_LENGTH);
    });
    // Events of a process already stopped (and maybe replaced by a new one) are ignored: stop() already failed its
    // pending requests, and the ones pending now belong to the new process.
    child.on('error', error => {
      if (this.child !== child) {
        return;
      }
      if (child.pid === undefined) {
        // It never started: the next request tries again
        this.child = null;
      } else {
        this.startupError = error;
      }
      this.failAll(error);
    });
    child.on('exit', (code, signal) => {
      if (this.child !== child) {
        return;
      }
      this.child = null;
      const details = this.stderr.trim();
      this.failAll(new Error(`OPC Classic helper exited unexpectedly (code ${code}, signal ${signal})${details ? `: ${details}` : ''}`));
    });
  }

  private handleLine(line: string): void {
    let response: OpcResponse;
    try {
      response = JSON.parse(line) as OpcResponse;
    } catch {
      return;
    }
    const requestId = response.requestId;
    if (!requestId) {
      return;
    }
    const pending = this.pending.get(requestId);
    if (!pending) {
      return;
    }
    if (response.progress) {
      // The command goes on: its time starts again
      clearTimeout(pending.timer);
      pending.timer = undefined;
      this.startTimer(pending);
      return;
    }
    this.pending.delete(requestId);
    clearTimeout(pending.timer);
    this.startNextTimer(pending.id);
    pending.resolve(response);
  }

  private failAll(error: Error): void {
    const pending = Array.from(this.pending.values());
    this.pending.clear();
    for (const request of pending) {
      clearTimeout(request.timer);
      request.reject(error);
    }
  }
}

let sharedBridge: OpcBridge | null = null;
let bridgeFactory: () => OpcBridge = () => new OpcBridge();

function acquireBridge(): OpcBridge {
  if (!sharedBridge || sharedBridge.retired) {
    sharedBridge = bridgeFactory();
  }
  sharedBridge.references++;
  return sharedBridge;
}

function releaseBridge(bridge: OpcBridge): void {
  bridge.references--;
  if (bridge.references > 0) {
    return;
  }
  bridge.stop();
  if (sharedBridge === bridge) {
    sharedBridge = null;
  }
}

/**
 * Test-only seam: swaps the factory used to create the shared bridge singleton (so tests can inject
 * a fake spawn without touching the real one) and resets reference counting. Not part of the
 * package's public surface for consumers — used only by this package's own spec.
 */
export function __resetSharedBridgeForTesting(factory?: () => OpcBridge): void {
  if (sharedBridge) {
    sharedBridge.stop();
  }
  sharedBridge = null;
  bridgeFactory = factory ?? (() => new OpcBridge());
}

/** How long the helper may go without a sign of the OPC server. No limit without timeout. */
function answerLimit(timeout: number | undefined, what: string, pause = 0): AnswerLimit | undefined {
  return timeout && timeout > 0
    ? { delay: timeout + pause + ANSWER_MARGIN, message: `${what} timed out: the OPC server did not answer within ${timeout} ms` }
    : undefined;
}

/**
 * One logical OPC Classic connection (DA or HDA). Any number of `OpcConnection`s — from the same or
 * different callers, against the same or different OPC servers — share a single
 * OIBusOpcClassicWindows child process under the hood, spawned lazily on the first `connect()` call
 * and torn down once the last connection using it calls `disconnect()`. Each connection gets its own
 * real `Opc.Server` on the .NET side, so reads/browses on different connections run fully
 * independently even against different servers.
 */
export class OpcConnection {
  private closed = false;

  private constructor(
    private readonly id: string,
    private readonly bridge: OpcBridge,
    readonly serverInfo: OpcServerInfo
  ) {}

  static async connect(host: string, serverName: string, mode: OpcMode, options: OpcConnectOptions = {}): Promise<OpcConnection> {
    if (process.platform !== 'win32') {
      throw new Error('OPC Classic requires Windows (DCOM interop is Windows-only)');
    }
    const bridge = acquireBridge();
    const id = crypto.randomUUID();
    try {
      const response = await bridge.send(
        { command: 'connect', id, host, serverName, mode },
        answerLimit(options.connectionTimeout, 'Connection')
      );
      if (!response.ok) {
        throw new Error(response.error ?? 'Unknown error while connecting');
      }
      return new OpcConnection(id, bridge, response.serverInfo!);
    } catch (error) {
      releaseBridge(bridge);
      throw error;
    }
  }

  /**
   * `nodeIds` is a flat list of exact OPC item ids — no name/type needed on the wire, since a
   * consuming application already knows which identifier it asked for: one given twice is read once.
   * Except for `timeout` and `onItemErrors`, `options` only matters for an HDA connection (aggregate/resampling/paging).
   *
   * Returns just the raw values found — no `ok` envelope. On failure the rejection's `message` is the
   * OPC/DCOM error text; logging it is left to the caller. When the server only fails some of the items
   * (an unknown one, for instance), the read resolves with the values of the other ones: give `onItemErrors`
   * to know which ones failed. A result larger than 256 MB is refused.
   */
  async read(startTime: string, endTime: string, nodeIds: Array<string>, options: OpcHdaReadOptions = {}): Promise<Array<OpcRawValue>> {
    if (this.closed) {
      throw new Error('Connection is closed');
    }
    const { timeout, onItemErrors, ...readOptions } = options;
    const response = await this.bridge.send(
      { command: 'read', id: this.id, startTime, endTime, items: nodeIds, ...readOptions },
      answerLimit(timeout, 'Read', options.intervalReadDelay ?? DEFAULT_INTERVAL_READ_DELAY)
    );
    if (response.error) {
      throw new Error(response.error);
    }
    if (response.itemErrors?.length) {
      onItemErrors?.(response.itemErrors);
    }
    return response.values ?? [];
  }

  async browse(nodeId: string, recursive: boolean, options: OpcRequestOptions = {}): Promise<Array<OpcNode>> {
    if (this.closed) {
      throw new Error('Connection is closed');
    }
    const response = await this.bridge.send({ command: 'browse', id: this.id, nodeId, recursive }, answerLimit(options.timeout, 'Browse'));
    if (response.error) {
      throw new Error(response.error);
    }
    return response.nodes ?? [];
  }

  /**
   * Closes the connection. What it is still running stops after its current call to the server, which gets 10 s to end, then
   * is given up: its promise rejects.
   */
  async disconnect(): Promise<void> {
    if (this.closed) {
      return;
    }
    this.closed = true;
    try {
      await this.bridge.send(
        { command: 'disconnect', id: this.id },
        { delay: DISCONNECT_TIMEOUT, message: 'Connection closed before the OPC server answered', immediate: true }
      );
    } catch {
      // Best-effort: the helper may already be gone (crash, prior stop). Either way this
      // connection's slot on the shared bridge is released below regardless.
    } finally {
      releaseBridge(this.bridge);
    }
  }
}
