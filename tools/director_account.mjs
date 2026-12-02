import { execFile, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { lstat, mkdir, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { request } from 'node:https';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';

export const directorFolder = join(process.env.LOCALAPPDATA || join(homedir(), 'AppData', 'Local'),
  'GullSync', 'Director');
export const creditsSite = 'https://www.ksanadock.ai';
export const creditsApi = 'https://api.ksanadock.ai';
const tokenPath = join(directorFolder, 'ksanadock-device.dpapi');
const deviceToken = /^kdt_[0-9a-f]{64}$/i;
const balanceSampleTimeout = 1800;
export const directorCreditModels = Object.freeze(['gemini-4-hydrogen']);

export class ProviderError extends Error {
  constructor(code, message, status = 0) {
    super(message);
    this.code = code;
    this.status = status;
  }
}

export function requestJson(url, { body, headers, signal, agent, timeout = 15000 } = {}) {
  const endpoint = new URL(url);
  if (endpoint.protocol !== 'https:' || endpoint.username || endpoint.password)
    throw new ProviderError('invalid_endpoint', '模型服务必须使用 HTTPS。');
  const json = body === undefined ? null : JSON.stringify(body);
  const deadline = AbortSignal.timeout(timeout);
  return new Promise((resolve, reject) => {
    const outgoing = request(endpoint, {
      method: json === null ? 'GET' : 'POST',
      headers: {
        Accept: 'application/json',
        ...(json === null ? {} : { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(json) }),
        ...headers,
      },
      rejectUnauthorized: true,
      agent,
      signal: signal ? AbortSignal.any([signal, deadline]) : deadline,
    }, response => {
      const maxBytes = 512 * 1024;
      const chunks = [];
      let length = 0;
      response.on('error', reject);
      response.on('data', chunk => {
        length += chunk.length;
        if (length > maxBytes) {
          response.destroy(new ProviderError('oversized_reply', '服务回复超出大小限制。'));
          return;
        }
        chunks.push(chunk);
      });
      response.on('end', () => {
        let data = null;
        try { data = JSON.parse(Buffer.concat(chunks).toString('utf8')); }
        catch { /* A server failure can also return HTML. Only its status is used. */ }
        resolve({ status: response.statusCode, data });
      });
    });
    outgoing.on('error', reject);
    outgoing.end(json);
  });
}

function protectWithWindows(input, encrypt) {
  if (process.platform !== 'win32')
    throw new ProviderError('unsupported_platform', '时空码头登录凭据需要 Windows 加密存储。');
  const root = process.env.SystemRoot || 'C:\\Windows';
  const powershell = join(root, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
  const operation = encrypt
    ? '$plain=[Text.Encoding]::UTF8.GetBytes($inputText); $result=[Security.Cryptography.ProtectedData]::Protect($plain,$entropy,$scope); [Console]::Write([Convert]::ToBase64String($result))'
    : '$encrypted=[Convert]::FromBase64String($inputText); $result=[Security.Cryptography.ProtectedData]::Unprotect($encrypted,$entropy,$scope); [Console]::Write([Text.Encoding]::UTF8.GetString($result))';
  const script = [
    "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.Security",
    "$entropy=[Text.Encoding]::UTF8.GetBytes('GullSync.Director.KsanaDock.v1')",
    '$scope=[Security.Cryptography.DataProtectionScope]::CurrentUser',
    '$inputText=[Console]::In.ReadToEnd()',
    operation,
  ].join('; ');
  return new Promise((resolve, reject) => {
    const encoded = Buffer.from(script, 'utf16le').toString('base64');
    const child = execFile(powershell, ['-NoProfile', '-NonInteractive', '-EncodedCommand', encoded],
      { encoding: 'utf8', windowsHide: true, timeout: 7000, maxBuffer: 8192 },
      (error, output) => error
        ? reject(new ProviderError('device_store_unavailable', '无法访问 Windows 加密凭据。'))
        : resolve(output.trim()));
    child.stdin.on('error', () => {});
    child.stdin.end(input, 'utf8');
  });
}

const windowsStore = {
  async read() {
    let file;
    try { file = await lstat(tokenPath); }
    catch (error) { if (error.code === 'ENOENT') return null; throw error; }
    if (!file.isFile() || file.size > 8192) return null;
    const token = await protectWithWindows(await readFile(tokenPath, 'utf8'), false);
    return deviceToken.test(token) ? token : null;
  },
  async write(token) {
    const encrypted = await protectWithWindows(token, true);
    if (!encrypted) throw new ProviderError('device_store_unavailable', '无法加密设备凭据。');
    await mkdir(directorFolder, { recursive: true });
    const temporary = join(directorFolder, randomUUID() + '.tmp');
    try {
      await writeFile(temporary, encrypted, { encoding: 'ascii', flag: 'wx', mode: 0o600 });
      await rename(temporary, tokenPath);
    } finally {
      await rm(temporary, { force: true }).catch(() => {});
    }
  },
  async clear() { await rm(tokenPath, { force: true }); },
};

function openSystemBrowser(url) {
  if (process.platform !== 'win32')
    throw new ProviderError('unsupported_platform', '此版本的时空码头登录仅支持 Windows。');
  const root = process.env.SystemRoot || 'C:\\Windows';
  return new Promise((resolve, reject) => {
    const browser = spawn(join(root, 'System32', 'rundll32.exe'), ['url.dll,FileProtocolHandler', url], {
      detached: true, windowsHide: true, stdio: 'ignore',
    });
    browser.once('error', () => reject(new ProviderError('browser_failed', '无法打开浏览器授权页。')));
    browser.once('spawn', () => { browser.unref(); resolve(); });
  });
}

function verifyPairing(data) {
  const code = data?.device_code;
  if (typeof code !== 'string' || !/^[0-9a-f]{48}$/i.test(code))
    throw new ProviderError('pairing_invalid', '网站没有返回有效的设备授权。');
  let url;
  try { url = new URL(data.verification_url); }
  catch { throw new ProviderError('pairing_invalid', '网站没有返回有效的设备授权地址。'); }
  if (url.protocol !== 'https:' || !['www.ksanadock.ai', 'ksanadock.ai'].includes(url.host) ||
      url.username || url.password || !/^\/(?:[a-z]{2}(?:-[A-Za-z]{2,4})?\/)?desktop-auth\/?$/.test(url.pathname) ||
      url.searchParams.get('code') !== code || url.hash)
    throw new ProviderError('pairing_invalid', '网站授权地址没有通过核对。');
  return {
    code, url: url.href,
    interval: Math.min(10, Math.max(2, Number(data.interval) || 3)) * 1000,
    duration: Math.min(600, Math.max(3, Number(data.expires_in) || 600)) * 1000,
  };
}

export function createCreditsAccount({ transport = requestJson, store = windowsStore, browser = openSystemBrowser,
  delay = sleep, time = Date.now } = {}) {
  const auth = token => ({ Authorization: 'Bearer ' + token });
  async function revoke(token, signal) {
    await transport(creditsSite + '/api/desktop/auth/logout', {
      body: {}, headers: auth(token), signal, timeout: 5000,
    }).catch(() => {});
  }
  async function readToken() {
    const token = await store.read();
    if (!token || !deviceToken.test(token))
      throw new ProviderError('login_required', '尚未登录时空码头。请在「导演设置」中登录。');
    return token;
  }
  async function gateway(path, token, body, signal, timeout) {
    const response = await transport(creditsApi + path, { body, headers: auth(token), signal, timeout });
    if (response.status === 401)
      throw new ProviderError('auth_expired', '时空码头登录已失效，请重新连接。', 401);
    if (response.status === 402)
      throw new ProviderError('insufficient_credits', '积分不足，或当前积分不适用于所选模型。', 402);
    const code = response.data?.error?.code;
    if (response.status === 503 && code === 'upstream_model_access')
      throw new ProviderError(code, '时空码头网关暂时无法访问所选模型，请切换模型。', 503);
    if (response.status === 503 && code === 'upstream_model_unavailable')
      throw new ProviderError(code, '所选模型的上游服务暂时不可用。', 503);
    if (response.status === 429 || (response.status === 503 && code === 'capacity_busy')) {
      const seconds = response.data?.error?.retry_after;
      const wait = Number.isInteger(seconds) && seconds > 0 && seconds <= 600 ? `${seconds} 秒后` : '稍后';
      throw new ProviderError('provider_busy', `时空码头模型繁忙，请${wait}再试。`, response.status);
    }
    if (response.status === 408 || response.status === 504 || (response.status === 503 && code === 'upstream_model_timeout'))
      throw new ProviderError('credits_gateway_timeout', '时空码头网关等待模型回复超时。', response.status);
    if (response.status !== 200 || !response.data)
      throw new ProviderError('credits_gateway', '时空码头服务暂时不可用。', response.status);
    return response.data;
  }
  async function readBalance(token, signal, timeout) {
    const data = await gateway('/v1/balance', token, undefined, signal, timeout);
    const credits = data.credits ?? data.balance;
    const balance = typeof credits === 'string' && credits.trim() ? Number(credits) : credits;
    if (!Number.isFinite(balance))
      throw new ProviderError('credits_gateway', '网站没有返回有效的积分余额。');
    return balance;
  }
  async function readModels(token, signal) {
    const data = await gateway('/v1/models', token, undefined, signal);
    if (!Array.isArray(data.data))
      throw new ProviderError('credits_gateway', '网关没有返回有效的模型列表。');
    return data.data.filter(model => typeof model?.id === 'string' && model.id !== 'auto' && model.selectable !== false);
  }
  const sampleBalance = (token, signal) => readBalance(token, signal, balanceSampleTimeout).catch(() => undefined);
  return {
    async login(signal) {
      const response = await transport(creditsSite + '/api/desktop/auth/start', {
        body: { device_name: 'GullSync 游戏导演 (Windows)' }, signal,
      });
      if (response.status !== 200)
        throw new ProviderError('pairing_start', '无法发起时空码头设备授权。', response.status);
      const attempt = verifyPairing(response.data);
      const expiresAt = time() + attempt.duration;
      await browser(attempt.url);
      while (time() < expiresAt) {
        await delay(attempt.interval, undefined, { signal });
        if (time() >= expiresAt) break;
        let poll;
        try {
          poll = await transport(creditsSite + '/api/desktop/auth/poll', {
            body: { device_code: attempt.code }, signal, timeout: 7000,
          });
        } catch {
          signal?.throwIfAborted();
          continue;
        }
        if (poll.status === 403)
          throw new ProviderError('account_restricted', '该账号当前无法授权设备。', 403);
        if (poll.status !== 200) continue;
        if (poll.data?.status === 'expired') break;
        if (poll.data?.status !== 'approved') continue;
        const token = poll.data.token;
        if (typeof token !== 'string' || !deviceToken.test(token))
          throw new ProviderError('pairing_invalid', '网站未返回有效的设备凭据。');
        const previous = await store.read().catch(() => null);
        try { await store.write(token); }
        catch (error) { await revoke(token, signal); throw error; }
        if (deviceToken.test(previous || '') && previous !== token) await revoke(previous, signal);
        return;
      }
      throw new ProviderError('pairing_expired', '授权已过期，请从游戏里重新发起登录。');
    },
    async logout(signal) {
      const token = await store.read().catch(() => null);
      await store.clear();
      if (deviceToken.test(token || '')) await revoke(token, signal);
    },
    async balance(signal) {
      return readBalance(await readToken(), signal);
    },
    async status(signal) {
      const token = await readToken();
      const balance = await readBalance(token, signal);
      return { balance, models: [...directorCreditModels] };
    },
    async chat(_modelId, signal) {
      const token = await readToken();
      const before = await sampleBalance(token, signal);
      const selectedId = directorCreditModels[0];
      let requested = 0;
      let completed = 0;
      return {
        model: selectedId,
        async complete(body, requestSignal, timeout) {
          requested++;
          const result = await gateway('/v1/chat/completions', token,
            { ...body, model: selectedId, stream: false }, requestSignal, timeout);
          completed++;
          return result;
        },
        async readCredits(requestSignal, partial = false) {
          const balance = requested ? await sampleBalance(token, requestSignal) : before;
          // The gateway does not send a per-request receipt. Other devices may also change the balance.
          const balanceDelta = requested && before !== undefined && balance !== undefined
            ? balance - before : undefined;
          const incomplete = requested > 0 && (completed !== requested || !Number.isFinite(balanceDelta));
          return {
            ...(balance !== undefined && { balance }),
            ...(Number.isFinite(balanceDelta) && { balanceDelta }),
            ...((partial || incomplete) && { partial: true }),
          };
        },
      };
    },
  };
}
