import { createServer } from 'node:http';
import { timingSafeEqual } from 'node:crypto';
import { execFile } from 'node:child_process';
import { access, appendFile, mkdtemp, readFile, rm, stat } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { promisify } from 'node:util';
import { createDirectorClassifier, createGoogleGenerator, parseGeneratedScript } from './prototype_hydrogen.mjs';
import { exportScriptGlb } from './three_script_export.mjs';

const HOST = '127.0.0.1';
const PORT = 18753;
const SERVICE = 'gullsync-hydrogen';
const VERSION = 1;
const PLANNER = 'threejs-script';
const MAX_BODY = 4096;
const MAX_QUERY = 256;
const MAX_MODEL = 2 * 1024 * 1024;
const MAX_GLB = 8 * 1024 * 1024;
const runProcess = promisify(execFile);
const utf8 = new TextDecoder('utf-8', { fatal: true });
const scriptErrors = Object.freeze({
  SCRIPT_SYNTAX: 'AI 返回的建模脚本有语法错误',
  SCRIPT_ENTRY: 'AI 返回的脚本缺少可执行的建模入口',
  SCRIPT_RUNTIME: 'AI 的建模脚本在执行时出错',
  SCRIPT_GEOMETRY: '建模脚本生成的网格数据无法导出',
  SCRIPT_TIMEOUT: '建模脚本在本机执行超时',
  SCRIPT_BOOTSTRAP: '本机的 Three.js 建模环境启动失败',
  SCRIPT_EXPORT: '本机无法把脚本生成的网格导出为 GLB',
});

function reply(res, status, data) {
  if (res.destroyed) return;
  const body = JSON.stringify(data);
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body),
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
    'Connection': 'close',
  });
  res.end(body);
}

function authorized(headers, expected) {
  if (headers?.length !== 1) return false;
  const candidate = Buffer.from(headers[0], 'utf8');
  return candidate.length === expected.length && timingSafeEqual(candidate, expected);
}

async function readQuery(req) {
  const sizes = req.headersDistinct['content-length'];
  const length = Number(sizes?.[0]);
  if (sizes?.length !== 1 || !Number.isInteger(length) || length <= 0 || length > MAX_BODY) {
    throw new Error('Bad request size.');
  }
  const chunks = [];
  let read = 0;
  for await (const chunk of req) {
    read += chunk.length;
    if (read > length) throw new Error('Bad request size.');
    chunks.push(chunk);
  }
  const body = JSON.parse(utf8.decode(Buffer.concat(chunks)));
  const query = typeof body?.query === 'string' ? body.query.trim() : '';
  if (!query || query.length > MAX_QUERY || /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(query)) throw new Error('Bad query.');
  return query;
}

function assertGulModel(bytes) {
  if (bytes.length < 12 || bytes.length > MAX_MODEL || bytes.toString('ascii', 0, 4) !== 'GUL1') {
    throw new Error('Bad GUL1 format.');
  }
  const vertices = bytes.readUInt32LE(4);
  const indices = bytes.readUInt32LE(8);
  if (vertices < 3 || vertices > 65_000 || indices < 3 || indices > 300_000 || indices % 3 !== 0 ||
      12 + 16 * vertices + 4 * indices !== bytes.length) throw new Error('Bad GUL1 size.');
}

function publicUsage(usage) {
  const counts = {};
  for (const key of ['promptTokenCount', 'candidatesTokenCount', 'thoughtsTokenCount', 'cachedContentTokenCount', 'totalTokenCount']) {
    const value = usage?.[key];
    if (Number.isSafeInteger(value) && value >= 0) counts[key] = value;
  }
  return counts;
}

const subprocessEnvironment = (() => {
  const result = {};
  for (const name of ['SystemRoot', 'WINDIR', 'TEMP', 'TMP']) {
    if (process.env[name]) result[name] = process.env[name];
  }
  return result;
})();

export function createAssetGenerator({ dependencies, converter, generatePlan, usageFile }) {
  return async (query, signal) => {
    const started = performance.now();
    const { plan, metrics } = await generatePlan(query, signal);
    signal?.throwIfAborted();
    let prop;
    try { prop = parseGeneratedScript(plan); }
    catch (error) {
      error.stage = 'validate-plan';
      error.usage = metrics.usage;
      throw error;
    }
    const { script, ...metadata } = prop;
    const output = await mkdtemp(join(tmpdir(), 'gullsync-hydrogen-'));
    try {
      const glbStarted = performance.now();
      const mesh = await exportScriptGlb(metadata.name, script, output, dependencies, signal);
      const glbMs = Math.round(performance.now() - glbStarted);
      if (mesh.glbBytes > MAX_GLB) throw new Error('Generated GLB exceeds the size limit.');
      signal?.throwIfAborted();

      const conversionStarted = performance.now();
      const modelFile = join(output, 'prop.gull');
      await runProcess(converter, ['model', join(output, 'prop.glb'), modelFile], {
        cwd: dependencies, windowsHide: true, env: subprocessEnvironment, timeout: 12_000, maxBuffer: 64 * 1024, signal,
      });
      if ((await stat(modelFile)).size > MAX_MODEL) throw new Error('Generated GUL1 exceeds the size limit.');
      const bytes = await readFile(modelFile);
      assertGulModel(bytes);
      const usage = {
        model: metrics.model,
        provider: metrics.provider,
        planner: PLANNER,
        apiMs: metrics.apiMs,
        glbMs,
        convertMs: Math.round(performance.now() - conversionStarted),
        totalMs: Math.round(performance.now() - started),
        triangles: mesh.triangles,
        modelBytes: bytes.length,
        usage: publicUsage(metrics.usage),
      };
      try { await appendFile(usageFile, JSON.stringify({ time: new Date().toISOString(), ...usage }) + '\n', 'utf8'); }
      catch { console.warn('GullSync Hydrogen: usage log could not be written.'); }
      return { ...metadata, modelBase64: bytes.toString('base64'), ...usage };
    } catch (error) {
      if (!signal?.aborted) {
        error.stage ??= 'mesh-conversion';
        error.usage = metrics.usage;
      }
      throw error;
    } finally {
      try { await rm(output, { recursive: true, force: true }); }
      catch { console.warn('GullSync Hydrogen: temporary model files could not be removed.'); }
    }
  };
}

export function createWorker({ token, port = PORT, generateAsset, classifyIntent, diagnosticFile }) {
  if (typeof token !== 'string' || !/^[a-f0-9]{64}$/i.test(token)) throw new Error('Invalid local authorization token.');
  const authorization = Buffer.from(`Bearer ${token}`, 'ascii');
  let generating = false;
  let classifying = false;
  const listener = createServer({ headersTimeout: 5000, requestTimeout: 10000, keepAliveTimeout: 1000, maxHeaderSize: 4096 }, async (req, res) => {
    const headers = req.headersDistinct;
    const expectedHost = `${HOST}:${listener.address()?.port ?? port}`;
    if (headers.host?.length !== 1 || headers.host[0] !== expectedHost || headers.origin || headers['transfer-encoding']) {
      reply(res, 403, { error: '只接受本机游戏的直接请求。' });
      return;
    }
    if (req.method === 'GET' && req.url === '/health') {
      reply(res, 200, { service: SERVICE, version: VERSION, ready: true, busy: generating, planner: PLANNER });
      return;
    }
    const intent = req.url === '/intent' && typeof classifyIntent === 'function';
    if (req.method !== 'POST' || (!intent && req.url !== '/generate')) {
      reply(res, 404, { error: '未找到接口。' });
      return;
    }
    if (!authorized(headers.authorization, authorization)) {
      reply(res, 401, { error: 'AI 建模服务授权失败。' });
      return;
    }
    if (intent ? classifying : generating) {
      reply(res, 409, { error: intent ? '上一条指令正在识别。' : '上一次建模仍在进行。' });
      return;
    }
    if (headers['content-type']?.length !== 1 || headers['content-type'][0].split(';')[0].trim().toLowerCase() !== 'application/json') {
      reply(res, 415, { error: '需要 JSON 请求。' });
      return;
    }
    let query;
    try { query = await readQuery(req); }
    catch {
      reply(res, 400, { error: '请输入 1 至 256 个字符的建模描述。' });
      return;
    }
    if (intent ? classifying : generating) {
      reply(res, 409, { error: intent ? '上一条指令正在识别。' : '上一次建模仍在进行。' });
      return;
    }
    const cancel = new AbortController();
    res.on('close', () => { if (!res.writableEnded) cancel.abort(); });
    if (intent) {
      classifying = true;
      try {
        const signal = AbortSignal.any([cancel.signal, AbortSignal.timeout(1450)]);
        const action = await classifyIntent(query, signal);
        signal.throwIfAborted();
        reply(res, 200, action);
      } catch {
        reply(res, 503, { error: '未能快速识别指令，请换一种说法。' });
      } finally { classifying = false; }
      return;
    }
    generating = true;
    try { reply(res, 200, await generateAsset(query, cancel.signal)); }
    catch (error) {
      const line = Number.isInteger(error?.line) && error.line > 0 ? error.line : undefined;
      if (diagnosticFile && !cancel.signal.aborted) {
        const stage = error?.stage || 'generation';
        const code = typeof error?.code === 'string' && /^[A-Z0-9_]{1,32}$/.test(error.code) ? error.code : undefined;
        const status = Number.isInteger(error?.upstreamStatus) ? error.upstreamStatus : undefined;
        try {
          await appendFile(diagnosticFile, JSON.stringify({
            time: new Date().toISOString(), stage, code, line, status, usage: publicUsage(error?.usage),
          }) + '\n', 'utf8');
        } catch { console.warn('GullSync Hydrogen: diagnostic log could not be written.'); }
      }
      if (error?.upstreamStatus === 429) reply(res, 429, { error: 'Google 建模服务当前达到用量限制。' });
      else if ([401, 403].includes(error?.upstreamStatus)) reply(res, 502, { error: 'Google 建模授权失败，请检查个人服务配置。' });
      else if (['missing-plan', 'parse-plan', 'validate-plan'].includes(error?.stage))
        reply(res, 502, { error: 'AI 返回的建模数据不可用，本次没有生成道具。' });
      else if (error?.stage === 'run-script') {
        const message = scriptErrors[error.code] ?? 'AI 的建模脚本未能生成可用的 3D 模型';
        reply(res, 502, { error: message + (line ? `（第 ${line} 行）。` : '。') });
      }
      else if (error?.stage === 'mesh-conversion')
        reply(res, 502, { error: '本机无法将这份模型转为游戏道具。' });
      else reply(res, 502, { error: 'AI 建模服务暂时无法完成请求，请稍后再试。' });
    } finally { generating = false; }
  });
  listener.maxConnections = 16;
  return listener;
}

async function main() {
  const [option, configPath, ...extras] = process.argv.slice(2);
  if (option !== '--config' || !configPath || extras.length) throw new Error('Expected --config PATH.');
  const filename = resolve(configPath);
  if ((await stat(filename)).size > MAX_BODY) throw new Error('Private configuration is too large.');
  const config = JSON.parse((await readFile(filename, 'utf8')).replace(/^\uFEFF/, ''));
  const directory = dirname(filename);
  if (config.envFile) process.loadEnvFile(resolve(directory, config.envFile));
  if (config.proxy) process.env.GULLSYNC_HYDROGEN_PROXY = config.proxy;
  const converter = join(directory, 'AssetConverter.exe');
  await access(converter);
  const require = createRequire(join(directory, 'package.json'));
  require.resolve('three');
  require.resolve('three/addons/exporters/GLTFExporter.js');
  require.resolve('quickjs-emscripten');
  require.resolve('acorn');
  const generateAsset = createAssetGenerator({
    dependencies: directory,
    converter,
    generatePlan: createGoogleGenerator(directory),
    usageFile: join(directory, 'usage.jsonl'),
  });
  const listener = createWorker({
    token: config.token,
    generateAsset,
    classifyIntent: createDirectorClassifier(directory),
    diagnosticFile: join(directory, 'diagnostics.jsonl'),
  });
  listener.on('error', error => {
    console.error(error.code === 'EADDRINUSE' ? 'GullSync Hydrogen: local port is already in use.' : 'GullSync Hydrogen: local listen failed.');
    process.exitCode = 1;
  });
  listener.listen(PORT, HOST);
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  main().catch(() => {
    console.error('GullSync Hydrogen: private configuration or local dependencies are unavailable.');
    process.exitCode = 1;
  });
}
