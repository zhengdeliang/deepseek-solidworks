import { spawn, execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const packageRoot = path.dirname(path.dirname(fileURLToPath(import.meta.url)));

export class SolidWorksBridgeError extends Error {
  constructor(message, code, details = {}) {
    super(message);
    this.name = 'SolidWorksBridgeError';
    this.code = code;
    this.step = details.step;
    this.retryable = Boolean(details.retryable);
  }
}

function decodeOutput(buffer) {
  if (!buffer) return '';
  const text = buffer.toString('utf8');
  if (!/[\uFFFD]/.test(text)) return text;
  try {
    return new TextDecoder('gbk').decode(buffer);
  } catch {
    return text;
  }
}

function findFromRegistry() {
  if (process.platform !== 'win32') return null;
  try {
    const clsidOutput = execFileSync('reg.exe', ['query', 'HKCR\\SldWorks.Application\\CLSID'], {
      encoding: 'buffer',
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'ignore'],
    });
    const match = decodeOutput(clsidOutput).match(/REG_SZ\s+([^\r\n]+)/i);
    if (!match) return null;
    const clsid = match[1].trim();
    const serverOutput = execFileSync('reg.exe', ['query', `HKCR\\CLSID\\${clsid}\\LocalServer32`], {
      encoding: 'buffer',
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'ignore'],
    });
    const serverMatch = decodeOutput(serverOutput).match(/REG_SZ\s+([^\r\n]+)/i);
    if (!serverMatch) return null;
    let command = serverMatch[1].trim();
    if (command.startsWith('"')) {
      const end = command.indexOf('"', 1);
      if (end > 0) command = command.slice(1, end);
    } else {
      const exeIndex = command.toLowerCase().indexOf('.exe');
      if (exeIndex >= 0) command = command.slice(0, exeIndex + 4);
    }
    return command && fs.existsSync(command) ? command : null;
  } catch {
    return null;
  }
}

export function detectSolidWorksExecutable(configured) {
  if (configured && fs.existsSync(configured)) return path.resolve(configured);
  const fromRegistry = findFromRegistry();
  if (fromRegistry) return fromRegistry;
  const candidates = [
    'C:\\Program Files\\SOLIDWORKS Corp\\SOLIDWORKS\\SLDWORKS.exe',
    'D:\\SW\\SOLIDWORKS\\SLDWORKS.exe',
  ];
  for (const candidate of candidates) {
    if (fs.existsSync(candidate)) return candidate;
  }
  return null;
}

export function findCsc() {
  const windir = process.env.WINDIR || process.env.SystemRoot || 'C:\\Windows';
  const candidates = [
    path.join(windir, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'),
    path.join(windir, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'),
  ];
  return candidates.find((candidate) => fs.existsSync(candidate)) || null;
}

function sourceFingerprint(interopDir, sourcePath) {
  const hash = crypto.createHash('sha256');
  hash.update(fs.readFileSync(sourcePath));
  for (const name of ['SolidWorks.Interop.sldworks.dll', 'SolidWorks.Interop.swconst.dll']) {
    const file = path.join(interopDir, name);
    hash.update(name);
    const stat = fs.statSync(file);
    hash.update(String(stat.size));
    hash.update(String(stat.mtimeMs));
  }
  return hash.digest('hex');
}

export function compileBridge({ executable, logger }) {
  if (process.platform !== 'win32') {
    throw new SolidWorksBridgeError('SolidWorks 自动化只能在 Windows 上运行。', 'NOT_WINDOWS');
  }
  const sourcePath = path.join(packageRoot, 'bridge', 'SwBridge.cs');
  if (!fs.existsSync(sourcePath)) {
    throw new SolidWorksBridgeError('插件里缺少 SolidWorks 辅助进程源码。', 'NO_BRIDGE_SOURCE');
  }
  const swExe = detectSolidWorksExecutable(executable);
  if (!swExe) {
    throw new SolidWorksBridgeError('找不到 SolidWorks 2021–2023。请在插件配置里填写 solidworksExecutable。', 'SW_NOT_FOUND');
  }
  const interopDir = path.join(path.dirname(swExe), 'api', 'redist');
  for (const name of ['SolidWorks.Interop.sldworks.dll', 'SolidWorks.Interop.swconst.dll']) {
    if (!fs.existsSync(path.join(interopDir, name))) {
      throw new SolidWorksBridgeError(`SolidWorks 安装目录里缺少 ${name}。请确认这是完整的桌面版安装。`, 'NO_INTEROP');
    }
  }
  const csc = findCsc();
  if (!csc) {
    throw new SolidWorksBridgeError('这台机器上没有 .NET Framework 4.x 的 csc.exe，无法编译 SolidWorks 辅助进程。', 'NO_CSC');
  }
  const fingerprint = sourceFingerprint(interopDir, sourcePath);
  const cacheBase = path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'dsh-solidworks', 'bridge');
  const cacheDir = path.join(cacheBase, fingerprint.slice(0, 16));
  const exe = path.join(cacheDir, 'SwBridge.exe');
  if (fs.existsSync(exe)) {
    logger?.debug?.(`SolidWorks bridge cache hit: ${exe}`);
    return { exe, cacheDir, swExe };
  }
  fs.mkdirSync(cacheDir, { recursive: true });
  for (const name of ['SolidWorks.Interop.sldworks.dll', 'SolidWorks.Interop.swconst.dll']) {
    fs.copyFileSync(path.join(interopDir, name), path.join(cacheDir, name));
  }
  const args = [
    '/nologo', '/target:exe', '/platform:x64', '/optimize+',
    `/out:${exe}`,
    `/r:${path.join(interopDir, 'SolidWorks.Interop.sldworks.dll')}`,
    `/r:${path.join(interopDir, 'SolidWorks.Interop.swconst.dll')}`,
    '/r:System.Web.Extensions.dll',
    '/r:System.Drawing.dll',
    sourcePath,
  ];
  logger?.debug?.(`Compiling SolidWorks bridge with ${csc}`);
  let output;
  try {
    output = execFileSync(csc, args, {
      encoding: 'buffer',
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
      cwd: cacheDir,
      maxBuffer: 16 * 1024 * 1024,
    });
  } catch (error) {
    const stderr = error.stderr ? decodeOutput(error.stderr) : '';
    const stdout = error.stdout ? decodeOutput(error.stdout) : '';
    throw new SolidWorksBridgeError(
      `编译 SolidWorks 辅助进程失败：\n${(stderr || stdout || error.message).slice(-4000)}`,
      'COMPILE_FAILED',
    );
  }
  if (!fs.existsSync(exe)) {
    throw new SolidWorksBridgeError(`编译命令结束，但没有生成 ${exe}。\n${decodeOutput(output).slice(-2000)}`, 'COMPILE_FAILED');
  }
  return { exe, cacheDir, swExe };
}

export class SolidWorksBridge {
  constructor({ executable, logger }) {
    this.executable = executable;
    this.logger = logger;
    this.proc = null;
    this.buffer = '';
    this.stderrTail = '';
    this.nextId = 1;
    this.pending = new Map();
    this.tail = Promise.resolve();
    this.started = null;
    this.compiled = null;
  }

  ensureCompiled() {
    if (!this.compiled) {
      this.compiled = Promise.resolve().then(() => compileBridge({
        executable: this.executable,
        logger: this.logger,
      }));
    }
    return this.compiled;
  }

  async ensureStarted() {
    if (this.proc && !this.proc.killed) return this.proc;
    if (this.started) return this.started;
    this.started = (async () => {
      const { exe, cacheDir } = await this.ensureCompiled();
      return new Promise((resolve, reject) => {
        const proc = spawn(exe, [], {
          cwd: cacheDir,
          windowsHide: true,
          stdio: ['pipe', 'pipe', 'pipe'],
        });
        this.proc = proc;
        this.buffer = '';
        this.stderrTail = '';
        proc.stdout.setEncoding('utf8');
        proc.stderr.setEncoding('utf8');
        proc.stdout.on('data', (chunk) => this.onStdout(chunk));
        proc.stderr.on('data', (chunk) => {
          this.stderrTail = (this.stderrTail + chunk).slice(-6000);
          this.logger?.debug?.(chunk.trimEnd());
        });
        proc.on('error', (error) => {
          this.failPending(new SolidWorksBridgeError(`SolidWorks 辅助进程启动失败：${error.message}`, 'HELPER_START_FAILED'));
          this.proc = null;
          this.started = null;
          reject(error);
        });
        proc.on('exit', (code, signal) => {
          this.logger?.debug?.(`SolidWorks bridge exited code=${code} signal=${signal}`);
          this.failPending(new SolidWorksBridgeError(
            `SolidWorks 辅助进程已退出（code=${code}, signal=${signal}）。${this.stderrTail ? `\n${this.stderrTail.slice(-2000)}` : ''}`,
            'HELPER_EXITED',
          ));
          this.proc = null;
          this.started = null;
        });
        resolve(proc);
      });
    })();
    try {
      return await this.started;
    } catch (error) {
      this.started = null;
      throw error;
    }
  }

  failPending(error) {
    for (const entry of this.pending.values()) {
      clearTimeout(entry.timer);
      entry.reject(error);
    }
    this.pending.clear();
  }

  onStdout(chunk) {
    this.buffer += chunk;
    let newline;
    while ((newline = this.buffer.indexOf('\n')) >= 0) {
      const line = this.buffer.slice(0, newline).replace(/\r$/, '');
      this.buffer = this.buffer.slice(newline + 1);
      if (!line.trim()) continue;
      let message;
      try {
        message = JSON.parse(line);
      } catch (error) {
        this.logger?.warn?.(`SolidWorks bridge wrote non-JSON output: ${line.slice(0, 200)}`);
        continue;
      }
      const entry = this.pending.get(message.id);
      if (!entry) continue;
      this.pending.delete(message.id);
      clearTimeout(entry.timer);
      if (message.ok) {
        entry.resolve(message.result);
      } else {
        const detail = message.error || {};
        entry.reject(new SolidWorksBridgeError(
          detail.message || 'SolidWorks 操作失败',
          detail.code || 'SW_ERROR',
          { step: detail.step, retryable: detail.retryable },
        ));
      }
    }
  }

  request(method, params = {}, options = {}) {
    const run = () => this.send(method, params, options);
    const result = this.tail.then(run, run);
    this.tail = result.then(() => undefined, () => undefined);
    return result;
  }

  async send(method, params, options) {
    const proc = await this.ensureStarted();
    if (!proc || proc.killed) {
      throw new SolidWorksBridgeError('SolidWorks 辅助进程不可用。', 'HELPER_UNAVAILABLE');
    }
    const id = String(this.nextId++);
    const timeoutMs = options.timeoutMs ?? 120000;
    const line = `${JSON.stringify({ id, method, params })}\n`;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new SolidWorksBridgeError(
          `SolidWorks 操作超时（${Math.round(timeoutMs / 1000)} 秒）。如果 SolidWorks 正卡在对话框，请先处理它，再重试。`,
          'SW_TIMEOUT',
          { retryable: true },
        ));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      proc.stdin.write(line, (error) => {
        if (error) {
          clearTimeout(timer);
          this.pending.delete(id);
          reject(new SolidWorksBridgeError(`无法发送命令给 SolidWorks 辅助进程：${error.message}`, 'HELPER_WRITE_FAILED'));
        }
      });
    });
  }

  close() {
    this.failPending(new SolidWorksBridgeError('插件已卸载。', 'HELPER_CLOSED'));
    if (this.proc && !this.proc.killed) {
      try { this.proc.kill(); } catch { }
    }
    this.proc = null;
    this.started = null;
  }
}

export { packageRoot };
