import { describe, it, beforeEach, afterEach, mock } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { PassThrough } from 'node:stream';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { OpcBridge, OpcConnection, __resetSharedBridgeForTesting, extractFromPkgSnapshotIfNeeded, resolveOpcBinaryPath } from './index';

/** A fake child process good enough to drive readline + event listeners the same way a real one would. */
class FakeChildProcess extends EventEmitter {
  stdout = new PassThrough();
  stderr = new PassThrough();
  stdin = Object.assign(new EventEmitter(), { write: mock.fn((_chunk: string) => true) });
  kill = mock.fn(() => true);

  respond(response: unknown): void {
    this.stdout.write(`${JSON.stringify(response)}\n`);
  }

  request(index: number): Record<string, unknown> {
    return JSON.parse((this.stdin.write.mock.calls[index].arguments[0] as string).trim());
  }

  lastRequest(): Record<string, unknown> {
    return this.request(this.stdin.write.mock.calls.length - 1);
  }
}

const setPkg = (enabled: boolean) => {
  if (enabled) {
    (process as unknown as { pkg?: unknown }).pkg = {};
  } else {
    delete (process as unknown as { pkg?: unknown }).pkg;
  }
};

const originalPlatform = process.platform;
function setPlatform(platform: NodeJS.Platform): void {
  Object.defineProperty(process, 'platform', { value: platform });
}

describe('OpcBridge', () => {
  let lastChild: FakeChildProcess;
  const spawnMock = mock.fn((_binary: string, _args: Array<string>, _options: unknown) => {
    lastChild = new FakeChildProcess();
    return lastChild as unknown as ReturnType<typeof spawnMock>;
  });

  beforeEach(() => {
    spawnMock.mock.resetCalls();
  });

  describe('resolveOpcBinaryPath', () => {
    afterEach(() => {
      delete process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY;
      delete process.env.OIBUS_OPC_CLASSIC_EXTRACT_DIR;
      setPkg(false);
      mock.restoreAll();
    });

    it('extracts the helper into OIBUS_OPC_CLASSIC_EXTRACT_DIR when running under pkg', () => {
      const extractDir = fs.mkdtempSync(path.join(os.tmpdir(), 'opc-classic-extract-dir-test-'));
      const originalArch = process.arch;
      const readFileSync = fs.readFileSync;
      const bundledPath = path.join(__dirname, '..', 'runtimes', 'win-x64', 'OIBusOpcClassicWindows.exe');
      mock.method(fs, 'readFileSync', ((file: fs.PathOrFileDescriptor, options?: unknown) =>
        file === bundledPath ? Buffer.from('bundled helper') : readFileSync(file, options as BufferEncoding)) as typeof fs.readFileSync);
      Object.defineProperty(process, 'arch', { value: 'x64' });
      process.env.OIBUS_OPC_CLASSIC_EXTRACT_DIR = extractDir;
      setPkg(true);
      try {
        const resolved = resolveOpcBinaryPath();
        assert.strictEqual(path.dirname(path.dirname(resolved)), path.join(extractDir, 'oibus-opc-classic'));
        assert.strictEqual(readFileSync(resolved, 'utf8'), 'bundled helper');
      } finally {
        Object.defineProperty(process, 'arch', { value: originalArch });
        fs.rmSync(extractDir, { recursive: true, force: true });
      }
    });

    it('returns the OIBUS_OPC_CLASSIC_WINDOWS_BINARY override when set', () => {
      process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY = 'C:\\custom\\OIBusOpcClassicWindows.exe';
      assert.strictEqual(resolveOpcBinaryPath(), 'C:\\custom\\OIBusOpcClassicWindows.exe');
    });

    it('throws for an unsupported architecture', () => {
      const originalArch = process.arch;
      Object.defineProperty(process, 'arch', { value: 'arm64' });
      try {
        assert.throws(() => resolveOpcBinaryPath(), /Unsupported architecture/);
      } finally {
        Object.defineProperty(process, 'arch', { value: originalArch });
      }
    });
  });

  // Exercised against throwaway scratch folders (not the package's own `runtimes/` folder or the real temp folder).
  describe('extractFromPkgSnapshotIfNeeded', () => {
    let scratchDir: string;
    let tmpDir: string;
    let bundledPath: string;

    beforeEach(() => {
      scratchDir = fs.mkdtempSync(path.join(os.tmpdir(), 'opc-classic-pkg-test-'));
      tmpDir = path.join(scratchDir, 'tmp');
      bundledPath = path.join(scratchDir, 'OIBusOpcClassicWindows.exe');
      fs.writeFileSync(bundledPath, 'fake binary contents');
    });

    afterEach(() => {
      setPkg(false);
      mock.restoreAll();
      fs.rmSync(scratchDir, { recursive: true, force: true });
    });

    it('returns the bundled path unchanged outside of a pkg bundle', () => {
      assert.strictEqual(extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), bundledPath);
      assert.strictEqual(fs.existsSync(tmpDir), false);
    });

    it('copies the binary to a folder named after its content when running under pkg', () => {
      setPkg(true);
      const resolved = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      assert.strictEqual(path.dirname(path.dirname(resolved)), path.join(tmpDir, 'oibus-opc-classic'));
      assert.match(path.basename(path.dirname(resolved)), /^[0-9a-f]{16}$/);
      assert.strictEqual(path.basename(resolved), 'OIBusOpcClassicWindows.exe');
      assert.strictEqual(fs.readFileSync(resolved, 'utf8'), 'fake binary contents');
      assert.deepStrictEqual(fs.readdirSync(path.dirname(resolved)), ['OIBusOpcClassicWindows.exe'], 'no temporary file left');
    });

    it('reuses an already extracted copy, which may be running', () => {
      setPkg(true);
      const first = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      const renameSync = mock.method(fs, 'renameSync');
      assert.strictEqual(extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), first);
      assert.strictEqual(renameSync.mock.calls.length, 0);
    });

    it('extracts another version of the binary to another folder', () => {
      setPkg(true);
      const first = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      fs.writeFileSync(bundledPath, 'new fake binary contents');
      const second = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      assert.notStrictEqual(second, first);
      assert.strictEqual(fs.readFileSync(second, 'utf8'), 'new fake binary contents');
      assert.strictEqual(fs.readFileSync(first, 'utf8'), 'fake binary contents');
    });

    it('uses the copy of another process that won the extraction race', () => {
      setPkg(true);
      mock.method(fs, 'renameSync', (_from: fs.PathLike, to: fs.PathLike) => {
        fs.writeFileSync(to, 'fake binary contents');
        throw new Error('EPERM: operation not permitted, rename');
      });
      const resolved = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      assert.strictEqual(fs.readFileSync(resolved, 'utf8'), 'fake binary contents');
      assert.deepStrictEqual(fs.readdirSync(path.dirname(resolved)), ['OIBusOpcClassicWindows.exe'], 'temporary file removed');
    });

    it('replaces an extracted copy that was altered, even with the same size', () => {
      setPkg(true);
      const first = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      fs.writeFileSync(first, 'FAKE BINARY CONTENTS');
      assert.strictEqual(extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), first);
      assert.strictEqual(fs.readFileSync(first, 'utf8'), 'fake binary contents');
    });

    it('refuses an altered copy that cannot be replaced (run by another process)', () => {
      setPkg(true);
      const first = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      fs.writeFileSync(first, 'FAKE BINARY CONTENTS');
      mock.method(fs, 'renameSync', () => {
        throw new Error('EBUSY: resource busy or locked, rename');
      });
      assert.throws(() => extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), /SHA-256 mismatch/);
      assert.deepStrictEqual(fs.readdirSync(path.dirname(first)), ['OIBusOpcClassicWindows.exe'], 'temporary file removed');
    });

    it('refuses the copy of another process that does not match the bundled binary', () => {
      setPkg(true);
      mock.method(fs, 'renameSync', (_from: fs.PathLike, to: fs.PathLike) => {
        fs.writeFileSync(to, 'tampered contents');
        throw new Error('EPERM: operation not permitted, rename');
      });
      assert.throws(() => extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), /SHA-256 mismatch/);
    });

    it('throws when the copy cannot be renamed into place', () => {
      setPkg(true);
      mock.method(fs, 'renameSync', () => {
        throw new Error('EACCES: permission denied, rename');
      });
      assert.throws(() => extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), /EACCES/);
    });

    it('removes the other files next to the helper, but not the copy another process is writing', () => {
      setPkg(true);
      const extracted = extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      const folder = path.dirname(extracted);
      const addFiles = () => {
        fs.writeFileSync(path.join(folder, 'version.dll'), 'other');
        fs.writeFileSync(`${extracted}.config`, 'other');
        fs.mkdirSync(`${extracted}.local`);
        fs.writeFileSync(path.join(`${extracted}.local`, 'version.dll'), 'other');
        fs.writeFileSync(`${extracted}.123.tmp`, 'being written');
      };
      addFiles();
      assert.strictEqual(extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir), extracted);
      assert.deepStrictEqual(fs.readdirSync(folder).sort(), ['OIBusOpcClassicWindows.exe', 'OIBusOpcClassicWindows.exe.123.tmp']);

      addFiles();
      fs.rmSync(extracted);
      extractFromPkgSnapshotIfNeeded(bundledPath, tmpDir);
      assert.deepStrictEqual(fs.readdirSync(folder).sort(), ['OIBusOpcClassicWindows.exe', 'OIBusOpcClassicWindows.exe.123.tmp']);
    });

    it('extracts to a folder of the Windows account by default, not to the temporary one', () => {
      const originalLocalAppData = process.env.LOCALAPPDATA;
      setPkg(true);
      try {
        process.env.LOCALAPPDATA = path.join(scratchDir, 'local');
        assert.ok(extractFromPkgSnapshotIfNeeded(bundledPath).startsWith(path.join(scratchDir, 'local', 'oibus-opc-classic')));
        delete process.env.LOCALAPPDATA;
        mock.method(os, 'homedir', () => path.join(scratchDir, 'home'));
        assert.ok(extractFromPkgSnapshotIfNeeded(bundledPath).startsWith(path.join(scratchDir, 'home', 'AppData', 'Local', 'oibus-opc-classic')));
      } finally {
        if (originalLocalAppData === undefined) {
          delete process.env.LOCALAPPDATA;
        } else {
          process.env.LOCALAPPDATA = originalLocalAppData;
        }
      }
    });
  });

  it('tags every outgoing command with a distinct requestId and resolves by matching it back', async () => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const bridge = new OpcBridge('binary.exe', spawnMock as any);
    const first = bridge.send({ command: 'read', id: 'a' });
    const second = bridge.send({ command: 'read', id: 'b' });

    const req1 = JSON.parse((lastChild.stdin.write.mock.calls[0].arguments[0] as string).trim());
    const req2 = JSON.parse((lastChild.stdin.write.mock.calls[1].arguments[0] as string).trim());
    assert.notStrictEqual(req1.requestId, req2.requestId);

    // Answer out of order — the second request's response arrives first.
    lastChild.respond({ requestId: req2.requestId, values: [] });
    lastChild.respond({ requestId: req1.requestId, values: [] });

    assert.deepStrictEqual(await second, { requestId: req2.requestId, values: [] });
    assert.deepStrictEqual(await first, { requestId: req1.requestId, values: [] });
  });

  it('fails every pending request when the process exits unexpectedly', async () => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const bridge = new OpcBridge('binary.exe', spawnMock as any);
    const pending = bridge.send({ command: 'read', id: 'a' });
    lastChild.emit('exit', 1, null);
    await assert.rejects(pending, { message: /exited unexpectedly/ });
    assert.strictEqual(bridge.isRunning, false);
  });

  it('fails a send() issued while spawning failed', async () => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const bridge = new OpcBridge('binary.exe', spawnMock as any);
    const pending = bridge.send({ command: 'connect', id: 'a' });
    lastChild.emit('error', new Error('spawn ENOENT'));
    await assert.rejects(pending, { message: 'spawn ENOENT' });
  });

  it('starts the helper again after a spawn that failed', async () => {
    const bridge = createBridge();
    const failed = bridge.send({ command: 'read', id: 'a' });
    lastChild.emit('error', new Error('spawn EACCES'));
    await assert.rejects(failed, { message: 'spawn EACCES' });

    const pending = bridge.send({ command: 'read', id: 'a' });
    assert.strictEqual(spawnMock.mock.calls.length, 2);
    lastChild.respond({ requestId: lastChild.lastRequest().requestId, values: [] });
    assert.deepStrictEqual((await pending).values, []);
  });

  it('resolves the binary, which checks it, before each start', async () => {
    process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY = 'first.exe';
    try {
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const bridge = new OpcBridge(undefined, spawnMock as any);
      const pending = bridge.send({ command: 'read', id: 'a' });
      process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY = 'second.exe';
      lastChild.emit('exit', 1, null);
      await assert.rejects(pending);
      const stopped = assert.rejects(bridge.send({ command: 'read', id: 'a' }));
      bridge.stop();
      await stopped;
      assert.deepStrictEqual(
        spawnMock.mock.calls.map(call => call.arguments[0]),
        ['first.exe', 'second.exe']
      );
    } finally {
      delete process.env.OIBUS_OPC_CLASSIC_WINDOWS_BINARY;
    }
  });

  it('stop() kills the process and rejects anything still pending', async () => {
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    const bridge = new OpcBridge('binary.exe', spawnMock as any);
    const pending = bridge.send({ command: 'read', id: 'a' });
    bridge.stop();
    await assert.rejects(pending, { message: 'OPC Classic helper process was stopped' });
    assert.strictEqual(lastChild.kill.mock.calls.length, 1);
  });

  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  const createBridge = () => new OpcBridge('binary.exe', spawnMock as any);

  it('spawns the helper with a hidden window', async () => {
    const bridge = createBridge();
    const pending = assert.rejects(bridge.send({ command: 'read', id: 'a' }));
    assert.deepStrictEqual(spawnMock.mock.calls[0].arguments[2], { stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true });
    bridge.stop();
    await pending;
  });

  it('tells what the helper wrote to stderr when it exits unexpectedly', async () => {
    const bridge = createBridge();
    const pending = bridge.send({ command: 'read', id: 'a' });
    lastChild.stderr.write('Unhandled exception. System.OutOfMemoryException\n');
    await new Promise(resolve => setImmediate(resolve));
    lastChild.emit('exit', 1, null);
    await assert.rejects(pending, {
      message: 'OPC Classic helper exited unexpectedly (code 1, signal null): Unhandled exception. System.OutOfMemoryException'
    });
  });

  it('ignores the late exit and error events of a stopped process', async () => {
    const bridge = createBridge();
    bridge.send({ command: 'read', id: 'a' }).catch(() => undefined);
    const stoppedChild = lastChild;
    bridge.stop();

    const pending = bridge.send({ command: 'read', id: 'a' });
    stoppedChild.emit('exit', null, 'SIGTERM');
    stoppedChild.emit('error', new Error('kill EPERM'));
    assert.strictEqual(bridge.isRunning, true);
    lastChild.respond({ requestId: lastChild.lastRequest().requestId, values: [] });
    await pending;
  });

  it('reads answers split over several chunks, and several answers in one chunk', async () => {
    const bridge = createBridge();
    const first = bridge.send({ command: 'x', id: 'a' });
    const second = bridge.send({ command: 'x', id: 'b' });
    const [answer1, answer2] = [0, 1].map(index => Buffer.from(`${JSON.stringify({ requestId: lastChild.request(index).requestId, error: 'é€' })}\r\n`));
    const all = Buffer.concat([answer1, answer2]);
    // Cut in the middle of the "é"
    const cut = all.indexOf(0xc3) + 1;
    lastChild.stdout.write(all.subarray(0, cut));
    lastChild.stdout.write(all.subarray(cut));
    assert.strictEqual((await first).error, 'é€');
    assert.strictEqual((await second).error, 'é€');
  });

  it('fails the pending requests, instead of the application, when the helper can no longer be written to', async () => {
    const bridge = createBridge();
    const pending = bridge.send({ command: 'x', id: 'a' });
    lastChild.stdin.emit('error', new Error('write EPIPE'));
    assert.strictEqual(lastChild.kill.mock.calls.length, 1);
    lastChild.emit('exit', 3, null);
    await assert.rejects(pending, { message: 'OPC Classic helper exited unexpectedly (code 3, signal null)' });
  });

  it('fails the pending requests, and replaces the helper, when an answer is too long to be read', async () => {
    const bridge = createBridge();
    const pending = bridge.send({ command: 'x', id: 'a' });
    const failure = assert.rejects(pending, { message: 'OPC Classic helper sent an answer that cannot be read: line longer than 500000000 bytes' });
    const chunk = Buffer.alloc(100_000_000, 'a');
    for (let i = 0; i < 6; i++) {
      lastChild.stdout.write(chunk);
    }
    await failure;
    assert.strictEqual(lastChild.kill.mock.calls.length, 1);
    assert.strictEqual(bridge.isRunning, false);
  });
});

describe('OpcConnection', () => {
  let lastChild: FakeChildProcess;
  const spawnMock = mock.fn((_binary: string, _args: Array<string>, _options: unknown) => {
    lastChild = new FakeChildProcess();
    return lastChild as unknown as ReturnType<typeof spawnMock>;
  });
  const fakeServerInfo = { vendorInfo: 'Matrikon Inc', productVersion: '1.9.8629', serverState: 'running' };

  beforeEach(() => {
    spawnMock.mock.resetCalls();
    setPlatform('win32');
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    __resetSharedBridgeForTesting(() => new OpcBridge('binary.exe', spawnMock as any));
  });

  afterEach(() => {
    setPlatform(originalPlatform);
  });

  it('rejects immediately on a non-Windows platform without touching the shared bridge', async () => {
    setPlatform('linux');
    await assert.rejects(OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da'), { message: /Windows/ });
    assert.strictEqual(spawnMock.mock.calls.length, 0);
  });

  it('connects with host/serverName/mode and exposes the returned serverInfo', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    const request = lastChild.lastRequest();
    assert.deepStrictEqual(
      { command: request.command, host: request.host, serverName: request.serverName, mode: request.mode },
      { command: 'connect', host: 'localhost', serverName: 'Matrikon.OPC.Simulation', mode: 'da' }
    );
    lastChild.respond({ ...request, ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;
    assert.deepStrictEqual(connection.serverInfo, fakeServerInfo);
  });

  it('shares one process across two concurrent connections and answers both independently', async () => {
    const firstConnectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const first = await firstConnectPromise;

    const secondConnectPromise = OpcConnection.connect('otherhost', 'Some.Other.Server', 'hda');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const second = await secondConnectPromise;

    assert.strictEqual(spawnMock.mock.calls.length, 1, 'only one helper process for both connections');

    const readA = first.read('2024-01-01T00:00:00.000Z', '2024-01-02T00:00:00.000Z', ['Random.Int1']);
    const readB = second.read('2024-01-01T00:00:00.000Z', '2024-01-02T00:00:00.000Z', ['Random.Int2']);
    const reqA = JSON.parse((lastChild.stdin.write.mock.calls[2].arguments[0] as string).trim());
    const reqB = JSON.parse((lastChild.stdin.write.mock.calls[3].arguments[0] as string).trim());
    assert.notStrictEqual(reqA.id, reqB.id, 'each connection keeps its own id');

    // Answer B first, then A — order must not matter.
    lastChild.respond({ requestId: reqB.requestId, values: [{ nodeId: 'Random.Int2', timestamp: 'x', value: '1', quality: '0xC0' }] });
    lastChild.respond({ requestId: reqA.requestId, values: [{ nodeId: 'Random.Int1', timestamp: 'x', value: '2', quality: '0xC0' }] });
    assert.deepStrictEqual(await readB, [{ nodeId: 'Random.Int2', timestamp: 'x', value: '1', quality: '0xC0' }]);
    assert.deepStrictEqual(await readA, [{ nodeId: 'Random.Int1', timestamp: 'x', value: '2', quality: '0xC0' }]);
  });

  it('keeps the shared process alive until the last connection disconnects', async () => {
    const firstPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const first = await firstPromise;

    const secondPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const second = await secondPromise;

    const firstDisconnect = first.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await firstDisconnect;
    assert.strictEqual(lastChild.kill.mock.calls.length, 0, 'still one connection using the shared process');

    const secondDisconnect = second.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await secondDisconnect;
    assert.strictEqual(lastChild.kill.mock.calls.length, 1, 'process stopped once the last connection left');
  });

  it('releases the shared process reference when connect() itself fails', async () => {
    const failingPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), error: 'Class not registered' });
    await assert.rejects(failingPromise, { message: 'Class not registered' });
    assert.strictEqual(lastChild.kill.mock.calls.length, 1, 'nothing else was using the process, so it is torn down');

    const nextPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    await nextPromise;
    assert.strictEqual(spawnMock.mock.calls.length, 2, 'a fresh process is spawned for the next attempt');
  });

  it('read() passes HDA options through and rejects when the helper reports a query failure', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'hda');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;

    const readPromise = connection.read('2024-01-01T00:00:00.000Z', '2024-01-02T00:00:00.000Z', ['Random.Int1'], {
      aggregate: 'average',
      resampling: '1h'
    });
    const request = lastChild.lastRequest();
    assert.strictEqual(request.aggregate, 'average');
    assert.strictEqual(request.resampling, '1h');
    lastChild.respond({ ...request, error: 'OPC RPC broken' });
    await assert.rejects(readPromise, { message: 'OPC RPC broken' });
  });

  it('read() resolves with the values it has when items failed, and gives their errors to onItemErrors', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Some.Server', 'hda');
    lastChild.respond({ requestId: lastChild.lastRequest().requestId, ok: true, serverInfo: {} });
    const connection = await connectPromise;
    const itemErrors = [{ nodeId: 'B', error: 'E_FAIL (0x80004005)' }];
    const values = [{ nodeId: 'A', timestamp: '2024-01-01T00:00:00.000Z', value: '1', quality: '0xC0' }];

    const withoutOption = connection.read('start', 'end', ['A', 'B']);
    lastChild.respond({ requestId: lastChild.lastRequest().requestId, values, itemErrors });
    assert.deepStrictEqual(await withoutOption, values);

    const onItemErrors = mock.fn();
    const withOption = connection.read('start', 'end', ['A', 'B'], { onItemErrors });
    lastChild.respond({ requestId: lastChild.lastRequest().requestId, values, itemErrors });
    assert.deepStrictEqual(await withOption, values);
    assert.deepStrictEqual(
      onItemErrors.mock.calls.map(call => call.arguments),
      [[itemErrors]]
    );
  });

  it('read() rejects once the connection is closed', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;
    const disconnectPromise = connection.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await disconnectPromise;

    await assert.rejects(connection.read('2024-01-01T00:00:00.000Z', '2024-01-02T00:00:00.000Z', ['Random.Int1']), {
      message: 'Connection is closed'
    });
  });

  it('browse() returns the node tree and rejects on failure', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;

    const browsePromise = connection.browse('', true);
    const request = lastChild.lastRequest();
    assert.strictEqual(request.command, 'browse');
    assert.strictEqual(request.recursive, true);
    const nodes = [{ name: 'Random', nodeId: 'Random', isItem: false, hasChildren: true, nodes: [] }];
    lastChild.respond({ ...request, nodes });
    assert.deepStrictEqual(await browsePromise, nodes);

    const failingBrowse = connection.browse('bad-node', false);
    lastChild.respond({ ...lastChild.lastRequest(), error: 'bad node id' });
    await assert.rejects(failingBrowse, { message: 'bad node id' });
  });

  it('browse() rejects once the connection is closed', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;
    const disconnectPromise = connection.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await disconnectPromise;

    await assert.rejects(connection.browse('', false), { message: 'Connection is closed' });
  });

  it('disconnect() is idempotent', async () => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da');
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    const connection = await connectPromise;
    const first = connection.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await first;

    await assert.doesNotReject(connection.disconnect());
    assert.strictEqual(lastChild.kill.mock.calls.length, 1);
  });

  const connect = async (options?: { connectionTimeout?: number }) => {
    const connectPromise = OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'hda', options);
    lastChild.respond({ ...lastChild.lastRequest(), ok: true, serverInfo: fakeServerInfo });
    return connectPromise;
  };
  const disconnect = async (connection: OpcConnection) => {
    const disconnectPromise = connection.disconnect();
    lastChild.respond({ ...lastChild.lastRequest(), ok: true });
    await disconnectPromise;
  };

  describe('when a call does not return', () => {
    beforeEach(() => {
      mock.timers.enable({ apis: ['setTimeout'] });
    });

    afterEach(() => {
      mock.timers.reset();
    });

    it('gives up its connection, and uses another process for the new ones', async () => {
      const connection = await connect();
      const other = await connect();
      const firstChild = lastChild;
      const id = firstChild.request(0).id;

      const stuck = assert.rejects(connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 }), { message: 'Read timed out: the OPC server did not answer within 30000 ms' });
      mock.timers.tick(35_200 - 1);
      assert.strictEqual(firstChild.stdin.write.mock.calls.length, 3, 'still waiting');
      mock.timers.tick(1);
      await stuck;
      assert.deepStrictEqual(firstChild.lastRequest(), { command: 'disconnect', id }, 'closed should the call end after all');
      await assert.rejects(connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 }), { message: 'Not connected' });

      // The other connection still works, on the same process
      const answered = other.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 });
      firstChild.respond({ requestId: firstChild.lastRequest().requestId, values: [] });
      await answered;

      const replacement = await connect();
      assert.strictEqual(spawnMock.mock.calls.length, 2);
      const secondChild = lastChild;

      // Not waited for: the helper would not answer
      await connection.disconnect();
      assert.strictEqual(firstChild.kill.mock.calls.length, 0, 'still used by the other connection');
      const otherDisconnect = other.disconnect();
      firstChild.respond({ requestId: firstChild.lastRequest().requestId, ok: true });
      await otherDisconnect;
      assert.strictEqual(firstChild.kill.mock.calls.length, 1, 'stopped with its last connection');
      assert.strictEqual(secondChild.kill.mock.calls.length, 0);
      await disconnect(replacement);
      assert.strictEqual(secondChild.kill.mock.calls.length, 1);
    });

    it('counts the time of a call from the end of the previous one of its connection', async () => {
      const connection = await connect();
      const first = connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 });
      const second = connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 });
      mock.timers.tick(35_200 - 1);
      lastChild.respond({ requestId: lastChild.request(1).requestId, values: [] });
      await first;
      mock.timers.tick(35_200 - 1);
      lastChild.respond({ requestId: lastChild.request(2).requestId, values: [] });
      await second;
    });

    it('starts the time of a read again each time the helper tells it goes on', async () => {
      const connection = await connect();
      const read = connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 });
      const { requestId } = lastChild.lastRequest();
      assert.strictEqual(lastChild.lastRequest().timeout, undefined, 'applied by the driver, not by the helper');
      for (let page = 0; page < 5; page++) {
        mock.timers.tick(35_200 - 1);
        lastChild.respond({ requestId, progress: true });
        await new Promise(resolve => setImmediate(resolve));
      }
      lastChild.respond({ requestId, values: [] });
      assert.deepStrictEqual(await read, []);
    });

    it('applies the timeouts of connect() and browse()', async () => {
      const connecting = assert.rejects(OpcConnection.connect('localhost', 'Matrikon.OPC.Simulation', 'da', { connectionTimeout: 1000 }), {
        message: 'Connection timed out: the OPC server did not answer within 1000 ms'
      });
      mock.timers.tick(6000);
      await connecting;
      assert.strictEqual(lastChild.kill.mock.calls.length, 1);

      const connection = await connect();
      const browsing = assert.rejects(connection.browse('', true, { timeout: 1000 }), {
        message: 'Browse timed out: the OPC server did not answer within 1000 ms'
      });
      mock.timers.tick(6000);
      await browsing;
    });

    it('does not wait for it more than 10 s to disconnect', async () => {
      const connection = await connect();
      const other = await connect();
      const running = assert.rejects(connection.read('2026-01-01T00:00:00.000Z', '2026-01-02T00:00:00.000Z', ['Random.Int1'], { timeout: 30_000 }), { message: /^Connection closed before / });
      const disconnected = connection.disconnect();
      mock.timers.tick(10_000);
      await disconnected;
      await running;
      assert.strictEqual(lastChild.kill.mock.calls.length, 0, 'still used by the other connection');
      await disconnect(other);
      assert.strictEqual(lastChild.kill.mock.calls.length, 1);
    });
  });
});
