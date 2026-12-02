import { execFile, spawn } from 'node:child_process';
import { access, mkdir, readdir, readFile, stat } from 'node:fs/promises';
import { homedir } from 'node:os';
import { delimiter, isAbsolute, join } from 'node:path';
import { createInterface } from 'node:readline';
import { pathToFileURL } from 'node:url';
import { promisify } from 'node:util';

import { directorTools, DirectorBridgeError, instructionsForSelection, isDirectorMutation, readDirectorSelection,
  readSession, runMcpTool, toolsForSelection } from './director_tools.mjs';
export { directorTools, toolDefinitions, DirectorBridgeError, readSession, runMcpTool } from './director_tools.mjs';

const exec = promisify(execFile);
const namespace = 'gullsync';
const protocol = '2025-11-25';
const maxLine = 512 * 1024;
const modelIdPattern = /^[A-Za-z0-9][A-Za-z0-9._:/-]{0,95}$/;
const maxModels = 64;
const clientInfo = { name: 'gullsync_director', title: 'GullSync 导演', version: '1.0.0' };
const instruction = (selection, lang = 'zh') => [
  lang === 'en'
    ? 'You are the in-game director for How to Fish (Fish Anything mod). Only use gullsync game tools to inspect and fulfill the player\'s request; do not access local files or other apps.'
    : '你是渔力全开的游戏导演。仅用 gullsync 游戏工具观察和执行用户指令，不读写电脑文件、不访问其他应用。',
  lang === 'en'
    ? 'Inspect unknown area/item/scene state first; respect tool parameter ranges and never fabricate item IDs or results.'
    : '玩家区域、物品或场景状态未知时先查询；游戏工具的参数有范围，不臆造物品 ID 或执行结果。',
  instructionsForSelection(selection),
  lang === 'en'
    ? 'When receiving pending or awaiting_consent, report the status without duplicating spawns.'
    : '收到 pending 或等待同意时，告诉玩家实际状态；不要重复发放或创建。',
  lang === 'en'
    ? 'Report outcomes concisely in English. Explain clearly if consent, loading, or a failure occurred.'
    : '用简短中文汇报结果。需要队友同意或加载时说清楚；工具返回失败时说明原因。',
].join('\n');

function safeError(error) {
  if (error instanceof DirectorBridgeError)
    return { ok: false, message: error.message, error: error.code, ...error.telemetry };
  return { ok: false, message: '本机 Codex 导演暂时不可用。', error: 'codex_unavailable' };
}

function codexServiceError(info) {
  if (!info) return null;
  const networkKinds = ['httpConnectionFailed', 'responseStreamConnectionFailed', 'responseStreamDisconnected', 'responseTooManyFailedAttempts'];
  const networkKind = typeof info === 'object' && networkKinds.find(kind => Object.hasOwn(info, kind));
  const status = networkKind && info[networkKind]?.httpStatusCode;
  if (info === 'unauthorized' || status === 401)
    return new DirectorBridgeError('codex_login_required', 'Codex 登录已失效，请在导演设置重新登录。');
  if (info === 'modelNotFound' || status === 403 || status === 404)
    return new DirectorBridgeError('codex_model_unavailable', '所选 Codex 模型不可用，请在导演设置查看模型权限和选项。');
  if (['usageLimitExceeded', 'rateLimitExceeded', 'sessionBudgetExceeded'].includes(info) || status === 429)
    return new DirectorBridgeError('codex_quota', 'Codex 当前达到用量或频率限制，请稍后再试。');
  if (['serverOverloaded', 'flexUnavailable', 'internalServerError'].includes(info) || status >= 500)
    return new DirectorBridgeError('codex_busy', 'Codex 服务暂时不可用，请稍后再试。');
  if (networkKind) return new DirectorBridgeError('codex_connection', 'Codex 连接中断，请检查网络。');
  if (info === 'contextWindowExceeded') return new DirectorBridgeError('codex_context', '指令和现有场景信息过长，请把操作拆成较小的步骤。');
  if (info === 'badRequest') return new DirectorBridgeError('codex_bad_request', 'Codex 拒绝了本次请求。请检查所选模型与本机客户端版本。');
  return null;
}

async function findCodex() {
  const executable = process.platform === 'win32' ? 'codex.exe' : 'codex';
  const explicit = process.env.GULLSYNC_CODEX_PATH;
  const directories = (process.env.PATH || '').split(delimiter).map(value => value.replace(/^"|"$/g, '')).filter(isAbsolute);
  const candidates = [...(explicit && isAbsolute(explicit) ? [explicit] : []), ...directories.map(dir => join(dir, executable))];
  for (const candidate of candidates) {
    try { await access(candidate); if ((await stat(candidate)).isFile()) return candidate; }
    catch { /* Try the next installed path. */ }
  }
  if (process.platform === 'win32' && process.env.LOCALAPPDATA) {
    const base = join(process.env.LOCALAPPDATA, 'OpenAI', 'Codex', 'bin');
    const entries = await readdir(base, { withFileTypes: true }).catch(() => []);
    const installed = await Promise.all(entries.filter(entry => entry.isDirectory()).map(async entry => {
      const path = join(base, entry.name, executable);
      const info = await stat(path).catch(() => null);
      return info?.isFile() ? { path, modified: info.mtimeMs } : null;
    }));
    const newest = installed.filter(Boolean).sort((left, right) => right.modified - left.modified)[0];
    if (newest) return newest.path;
  }
  throw new DirectorBridgeError('codex_not_installed', '找不到本机 Codex。请先安装 Codex CLI 或 ChatGPT 桌面版。');
}

function codexEnvironment() {
  // The Codex process owns its cached login. The game never opens its credential file.
  // Avoid inheriting developer API keys or injecting the game's bridge token into Codex.
  const names = /^(?:PATH|PATHEXT|SYSTEMROOT|WINDIR|SYSTEMDRIVE|COMSPEC|LOCALAPPDATA|APPDATA|PROGRAMDATA|PROGRAMFILES(?:\(X86\))?|USERPROFILE|USERNAME|USERDOMAIN|HOMEPATH|HOMEDRIVE|HOME|TEMP|TMPDIR|TMP|HTTP_PROXY|HTTPS_PROXY|ALL_PROXY|NO_PROXY|XDG_CONFIG_HOME|XDG_DATA_HOME|XDG_RUNTIME_DIR|DBUS_SESSION_BUS_ADDRESS|DISPLAY|WAYLAND_DISPLAY|CODEX_HOME)$/i;
  return Object.fromEntries(Object.entries(process.env).filter(([name]) => names.test(name)));
}

async function useConfiguredLoopbackProxy(env) {
  if (Object.entries(env).some(([name, value]) => /^(HTTPS_PROXY|ALL_PROXY)$/i.test(name) && value) ||
      !process.env.LOCALAPPDATA) return;
  const file = join(process.env.LOCALAPPDATA, 'GullSync', 'Hydrogen', 'config.json');
  try {
    const info = await stat(file);
    if (!info.isFile() || info.size > 4096) return;
    const settings = JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/, ''));
    const proxy = new URL(settings.proxy);
    if (proxy.protocol !== 'http:' || !['127.0.0.1', '[::1]'].includes(proxy.hostname) || !proxy.port ||
        proxy.username || proxy.password || proxy.pathname !== '/' || proxy.search || proxy.hash) return;
    env.HTTPS_PROXY = proxy.origin;
  } catch { /* A missing optional proxy leaves Codex on its normal connection. */ }
}

async function runtimeOptions(forTurn = false) {
  const binary = await findCodex();
  const cwd = join(process.env.LOCALAPPDATA || homedir(), 'GullSync', 'Director', 'Runtime');
  await mkdir(cwd, { recursive: true });
  const env = codexEnvironment();
  await useConfiguredLoopbackProxy(env);
  const config = [
    'sandbox_mode="read-only"',
    'approval_policy="never"',
    'model_provider="openai"',
    'web_search="disabled"',
    'features.shell_tool=false',
    'features.unified_exec=false',
    'features.apps=false',
    'features.plugins=false',
    'features.computer_use=false',
    'features.multi_agent=false',
    'features.multi_agent_v2=false',
  ];
  // Disable personal MCP configuration for the F11 agent so it only receives the game tools.
  if (forTurn) {
    let mcp;
    try {
      const { stdout } = await exec(binary, ['mcp', 'list', '--json'], { cwd, env, timeout: 8000, maxBuffer: maxLine, windowsHide: true });
      mcp = JSON.parse(stdout);
      if (!Array.isArray(mcp) || mcp.some(server => typeof server?.name !== 'string' || !/^[A-Za-z0-9_-]{1,160}$/.test(server.name)))
        throw new Error();
    } catch {
      throw new DirectorBridgeError('codex_config', '无法检查本机 Codex 工具配置，请更新 Codex 后重试。');
    }
    // A plug-in catalog entry can disappear when plug-ins are disabled. Supply a complete
    // disabled definition so even that case remains valid and cannot start any server.
    for (const { name } of mcp) config.push(`mcp_servers.${name}={command="codex",args=["--version"],enabled=false}`);
  }
  return {
    binary, cwd, env,
    processArgs: ['app-server', '--listen', 'stdio://', ...config.flatMap(setting => ['-c', setting])],
  };
}

class AppServer {
  #child;
  #pending = new Map();
  #watchers = new Set();
  #failure;
  #id = 0;
  #handler;
  #signal;
  #onAbort;

  constructor({ binary, cwd, env, processArgs }, signal, handler) {
    this.#handler = handler;
    this.#signal = signal;
    this.#child = spawn(binary, processArgs, { cwd, env, windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'] });
    this.#child.on('error', () => this.#fail(new DirectorBridgeError('codex_unavailable', '未能启动本机 Codex。')));
    this.#child.on('exit', () => this.#fail(new DirectorBridgeError('codex_disconnected', '本机 Codex 会话已结束。')));
    this.#child.stdin.on('error', () => this.#fail(new DirectorBridgeError('codex_disconnected', '本机 Codex 无法继续接收指令。')));
    createInterface({ input: this.#child.stdout, crlfDelay: Infinity }).on('line', line => this.#receive(line));
    this.#onAbort = () => {
      this.#fail(new DirectorBridgeError('codex_timeout', '等待 Codex 超时。若操作已发出，请先查看游戏状态再重试。'));
      this.#child.kill();
    };
    if (signal.aborted) this.#onAbort();
    else signal.addEventListener('abort', this.#onAbort, { once: true });
  }

  #fail(error) {
    if (this.#failure) return;
    this.#failure = error;
    for (const pending of this.#pending.values()) pending.reject(error);
    this.#pending.clear();
    for (const pending of this.#watchers) pending.reject(error);
    this.#watchers.clear();
  }

  write(packet) {
    if (this.#failure) throw this.#failure;
    this.#child.stdin.write(JSON.stringify(packet) + '\n');
  }

  request(method, params = {}) {
    if (this.#failure) return Promise.reject(this.#failure);
    const id = ++this.#id;
    return new Promise((resolve, reject) => {
      this.#pending.set(id, { resolve, reject, method });
      try { this.write({ id, method, params }); }
      catch (error) {
        this.#pending.delete(id);
        reject(error);
      }
    });
  }

  waitFor(method, matches = () => true) {
    if (this.#failure) return Promise.reject(this.#failure);
    const completion = new Promise((resolve, reject) => this.#watchers.add({ method, matches, resolve, reject }));
    // A server may fail before the request associated with this notification returns.
    completion.catch(() => {});
    return completion;
  }

  async initialize() {
    await this.request('initialize', { clientInfo, capabilities: { experimentalApi: true } });
    this.write({ method: 'initialized', params: {} });
  }

  #receive(line) {
    if (this.#failure || Buffer.byteLength(line) > maxLine) return;
    let packet;
    try { packet = JSON.parse(line); }
    catch { return; }
    if (!packet || typeof packet !== 'object') return;
    if (packet.id !== undefined && packet.method) {
      void this.#respond(packet);
      return;
    }
    if (packet.id !== undefined) {
      const pending = this.#pending.get(packet.id);
      if (!pending) return;
      this.#pending.delete(packet.id);
      if (packet.error) pending.reject(codexServiceError(packet.error.data?.codexErrorInfo || packet.error.data?.error?.codexErrorInfo) ||
        new DirectorBridgeError('codex_rpc_error', `Codex 无法处理 ${pending.method}。请检查登录状态及客户端版本。`));
      else pending.resolve(packet.result);
      return;
    }
    for (const watcher of this.#watchers) {
      if (packet.method !== watcher.method || !watcher.matches(packet.params)) continue;
      this.#watchers.delete(watcher);
      watcher.resolve(packet.params);
    }
    this.onEvent?.(packet.method, packet.params);
  }

  async #respond({ id, method, params }) {
    try {
      if (method === 'item/tool/call' && this.#handler) {
        const outcome = await this.#handler(params);
        this.write({ id, result: { success: outcome.ok, contentItems: [{ type: 'inputText', text: JSON.stringify(outcome) }] } });
      } else if (method === 'item/commandExecution/requestApproval' || method === 'item/fileChange/requestApproval') {
        this.write({ id, result: { decision: 'decline' } });
      } else if (method === 'item/permissions/requestApproval') {
        this.write({ id, result: { permissions: {}, scope: 'turn' } });
      } else {
        this.write({ id, error: { code: -32601, message: 'Only GullSync game tools are available.' } });
      }
    } catch (error) {
      if (!this.#failure) this.write({ id, error: { code: -32000, message: safeError(error).message } });
    }
  }

  close() {
    this.#signal.removeEventListener('abort', this.#onAbort);
    this.#fail(new DirectorBridgeError('codex_disconnected', '本机 Codex 会话已关闭。'));
    this.#child.stdin.end();
    this.#child.kill();
  }
}

function timeout(ms, signal) {
  const deadline = AbortSignal.timeout(ms);
  return signal ? AbortSignal.any([signal, deadline]) : deadline;
}

function hasChatGptAccount(info) {
  return ['chatgpt', 'chatgptAuthTokens'].includes(info?.account?.type);
}

const usageFields = ['inputTokens', 'cachedInputTokens', 'outputTokens', 'reasoningOutputTokens', 'totalTokens'];

function readTurnUsage(value) {
  const usage = Object.fromEntries(usageFields
    .filter(name => Number.isSafeInteger(value?.[name]) && value[name] >= 0)
    .map(name => [name, value[name]]));
  return Object.keys(usage).length ? usage : undefined;
}

function readQuotaWindow(value, previous) {
  const usedPercent = value?.usedPercent;
  if (!Number.isFinite(usedPercent) || usedPercent < 0 || usedPercent > 100) return previous;
  const windowMinutes = value.windowDurationMins;
  const resetsAt = value.resetsAt;
  return {
    ...previous, usedPercent,
    ...(Number.isSafeInteger(windowMinutes) && windowMinutes > 0 && { windowMinutes }),
    ...(Number.isSafeInteger(resetsAt) && resetsAt > 0 && { resetsAt }),
  };
}

function readQuota(snapshot, previous = {}) {
  const balance = snapshot?.credits?.balance;
  const creditBalance = typeof balance === 'string' && /^\d+(?:\.\d+)?$/.test(balance) ? Number(balance) : balance;
  return {
    ...previous,
    primary: readQuotaWindow(snapshot?.primary, previous.primary),
    secondary: readQuotaWindow(snapshot?.secondary, previous.secondary),
    ...(Number.isFinite(creditBalance) && creditBalance >= 0 && creditBalance <= Number.MAX_SAFE_INTEGER && { creditBalance }),
    ...(typeof snapshot?.credits?.unlimited === 'boolean' && { unlimited: snapshot.credits.unlimited }),
  };
}

function reportQuota(snapshot) {
  if (!snapshot) return {};
  const { primary, secondary, creditBalance, unlimited } = snapshot;
  const windows = [primary && { kind: 'primary', ...primary }, secondary && { kind: 'secondary', ...secondary }].filter(Boolean);
  if (!windows.length && creditBalance === undefined && unlimited === undefined) return {};
  return { quota: { windows, creditBalance, unlimited } };
}

async function accountQuota(server) {
  let timer;
  try {
    const result = await Promise.race([
      server.request('account/rateLimits/read'),
      new Promise(resolve => { timer = setTimeout(resolve, 2800); }),
    ]);
    return reportQuota(readQuota(result?.rateLimitsByLimitId?.codex ?? result?.rateLimits));
  } catch { return {}; }
  finally { clearTimeout(timer); }
}

export async function codexStatus() {
  const options = await runtimeOptions();
  const server = new AppServer(options, timeout(10000));
  try {
    await server.initialize();
    const info = await server.request('account/read', { refreshToken: false });
    if (!hasChatGptAccount(info))
      return { ok: false, message: '请先使用 ChatGPT 登录本机 Codex。', error: 'codex_login_required' };
    return { ok: true, message: '本机 Codex 已使用 ChatGPT 登录。', ...await accountQuota(server) };
  } finally { server.close(); }
}

export async function codexModels() {
  const options = await runtimeOptions();
  const server = new AppServer(options, timeout(15000));
  try {
    await server.initialize();
    if (!hasChatGptAccount(await server.request('account/read', { refreshToken: false })))
      throw new DirectorBridgeError('codex_login_required', '请先使用 ChatGPT 登录本机 Codex。');

    const models = new Map();
    const cursors = new Set();
    let cursor;
    for (let page = 0; page < 8 && models.size < maxModels; ++page) {
      const result = await server.request('model/list', { cursor, limit: 32, includeHidden: false });
      if (!Array.isArray(result?.data))
        throw new DirectorBridgeError('codex_models_invalid', 'Codex 未返回可读取的模型列表。');
      for (const entry of result.data) {
        const id = entry?.model;
        if (entry?.hidden === true || typeof id !== 'string' || !modelIdPattern.test(id) || models.has(id)) continue;
        const displayName = typeof entry.displayName === 'string'
          ? entry.displayName.replace(/[\p{Cc}\p{Cf}<>"\\]/gu, '').trim().slice(0, 80) : '';
        models.set(id, { id, displayName: displayName || id, isDefault: entry.isDefault === true });
        if (models.size >= maxModels) break;
      }
      cursor = result.nextCursor;
      if (typeof cursor !== 'string' || !cursor.length || cursor.length > 4096 || cursors.has(cursor)) break;
      cursors.add(cursor);
    }
    return { ok: true, message: models.size ? '已读取 Codex 模型列表。' : 'Codex 暂未列出可选模型，可以使用默认模型。',
      data: { models: [...models.values()] } };
  } finally { server.close(); }
}

function openBrowser(value) {
  const url = new URL(value);
  if (url.protocol !== 'https:' || !['auth.openai.com', 'chatgpt.com', 'auth0.openai.com'].includes(url.hostname) ||
      url.username || url.password) throw new DirectorBridgeError('codex_login_url', 'Codex 返回了无法验证的登录地址。');
  const command = process.platform === 'win32' ? 'rundll32.exe' : process.platform === 'darwin' ? 'open' : 'xdg-open';
  const args = process.platform === 'win32' ? ['url.dll,FileProtocolHandler', url.href] : [url.href];
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { stdio: 'ignore', detached: true, windowsHide: true });
    child.once('error', () => reject(new DirectorBridgeError('codex_login_browser', '没能打开浏览器。请先使用 Codex 客户端登录 ChatGPT。')));
    child.once('spawn', () => { child.unref(); resolve(); });
  });
}

async function codexLogin() {
  const options = await runtimeOptions();
  const server = new AppServer(options, timeout(120000));
  try {
    await server.initialize();
    const account = await server.request('account/read', { refreshToken: false });
    if (hasChatGptAccount(account))
      return { ok: true, message: '本机 Codex 已使用 ChatGPT 登录。', ...await accountQuota(server) };
    let loginId;
    const done = server.waitFor('account/login/completed', params => params?.loginId === loginId);
    const result = await server.request('account/login/start', { type: 'chatgpt', useHostedLoginSuccessPage: true, appBrand: 'chatgpt' });
    if (result?.type !== 'chatgpt' || typeof result.authUrl !== 'string' || !result.loginId)
      throw new DirectorBridgeError('codex_login_unavailable', '本机 Codex 未能开始 ChatGPT 登录。');
    loginId = result.loginId;
    await openBrowser(result.authUrl);
    if (!(await done)?.success) throw new DirectorBridgeError('codex_login_failed', 'ChatGPT 登录未完成。');
    return { ok: true, message: '本机 Codex 已登录。', ...await accountQuota(server) };
  } finally { server.close(); }
}

export async function requestCodexTurn(prompt, signal, model, requestedSelection, requestedAsset = null, lang = 'zh') {
  if (typeof prompt !== 'string' || !(prompt = prompt.trim()) || prompt.length > 1024 || /[\p{Cc}\p{Cf}]/u.test(prompt))
    throw new DirectorBridgeError('invalid_prompt', '请输入 1 到 1024 个字符的导演指令。');
  if (model != null && model !== '' && (typeof model !== 'string' || !modelIdPattern.test(model)))
    throw new DirectorBridgeError('codex_invalid_model', '请选择有效的 Codex 模型，或使用默认模型。');
  const asset = requestedAsset ? await import('./director_asset.mjs') : null;
  const creatureOnly = requestedAsset?.creatureOnly === true;
  if (asset) prompt = asset.readAssetPrompt(prompt);
  const convert = asset ? await asset.prepareDirectorAsset() : null;
  const selection = asset ? null : readDirectorSelection(requestedSelection);
  const turnTools = asset ? [] : toolsForSelection(selection);
  const session = asset ? null : await readSession();
  const options = await runtimeOptions(true);
  const deadline = timeout(asset ? 85000 : 65000, signal);
  const allowed = new Set(turnTools.map(tool => tool.name));
  let thread, turn, active = false, lastOutcome, lastAction, final = '';
  let phase = '启动', uncertainMutation = false, confirmedAction, completedMutations = 0;
  let quota;
  const usageByTurn = new Map();
  function telemetry(partial = false) {
    // Each F11 instruction starts a new ephemeral thread. The cumulative total
    // already includes all model requests made while completing that instruction.
    const usage = turn ? usageByTurn.get(turn) : usageByTurn.size === 1 ? usageByTurn.values().next().value : undefined;
    return { ...reportQuota(quota), ...(usage && { usage: { ...usage, ...(partial && { partial: true }) } }) };
  }

  const seen = new Map();
  let queue = Promise.resolve();
  const server = new AppServer(options, deadline, async request => {
    if (!active || request?.threadId !== thread || typeof request?.turnId !== 'string' ||
        (turn && request.turnId !== turn) || (request.namespace && request.namespace !== namespace) ||
        typeof request.callId !== 'string' || !request.callId.length || request.callId.length > 150) {
      return { ok: false, message: '这次游戏操作超出了当前回合范围。' };
    }
    if (!allowed.has(request.tool))
      return { ok: false, message: '当前指令无法使用这个游戏工具。' };
    if (seen.has(request.callId)) return seen.get(request.callId);
    if (seen.size >= 12) return { ok: false, message: '这次游戏操作已达到调用上限。' };
    const run = queue.then(async () => {
      const mutates = isDirectorMutation(request.tool);
      if (selection && mutates && confirmedAction?.ok)
        return { ok: false, message: '本次选区操作已经完成。' };
      const alreadyUncertain = uncertainMutation;
      if (mutates) uncertainMutation = true;
      try {
        lastOutcome = await runMcpTool(request.tool, request.arguments, session, deadline, selection);
        if (mutates) {
          confirmedAction = lastOutcome;
          uncertainMutation = alreadyUncertain;
          if (confirmedAction.ok) completedMutations++;
        }
      } catch (error) {
        lastOutcome = safeError(error);
        if (error?.code === 'invalid_tool') uncertainMutation = alreadyUncertain;
      }
      if (mutates) lastAction = lastOutcome;
      return lastOutcome;
    });
    seen.set(request.callId, run);
    queue = run;
    return run;
  });
  server.onEvent = (method, params) => {
    if (method === 'account/rateLimits/updated') {
      const snapshot = params?.rateLimits;
      if (snapshot && (snapshot.limitId == null || snapshot.limitId === 'codex'))
        quota = readQuota(snapshot, quota);
      return;
    }
    if (!thread || params?.threadId !== thread || (turn && params.turnId !== turn)) return;
    if (method === 'item/completed' && params.item?.type === 'agentMessage') final = params.item.text || final;
    if (method === 'thread/tokenUsage/updated' && typeof params.turnId === 'string' && params.turnId) {
      const usage = readTurnUsage(params.tokenUsage?.total);
      if (usage) usageByTurn.set(params.turnId, usage);
    }
  };
  try {
    const initiated = performance.now();
    await server.initialize();
    phase = '检查登录';
    const info = await server.request('account/read', { refreshToken: false });
    if (!hasChatGptAccount(info))
      throw new DirectorBridgeError('codex_login_required', '请先使用 ChatGPT 登录本机 Codex，或切换到 API 模式。');
    phase = '创建会话';
    const started = await server.request('thread/start', {
      cwd: options.cwd, approvalPolicy: 'never', sandbox: 'read-only', ephemeral: true,
      ...(model && { model }),
      developerInstructions: asset ? asset.buildAssetInstructions(creatureOnly) : instruction(selection, lang),
      ...(asset ? {} : { dynamicTools: [{ type: 'namespace', name: namespace, description: '本机游戏导演工具',
        tools: turnTools.map(t => ({ type: 'function', ...t })) }] }),
    });
    thread = started?.thread?.id;
    if (!thread) throw new DirectorBridgeError('codex_thread', '未能开始 Codex 导演会话。');
    const completed = server.waitFor('turn/completed', params => params?.threadId === thread && (!turn || params?.turn?.id === turn));
    active = true;
    phase = '处理指令';
    const running = await server.request('turn/start', {
      threadId: thread, input: [{ type: 'text', text: prompt }],
      ...(model ? { model } : { effort: 'low' }), approvalPolicy: 'never',
      sandboxPolicy: { type: 'readOnly', networkAccess: false },
      ...(asset && { outputSchema: asset.assetSchema(creatureOnly, true) }),
    });
    turn = running?.turn?.id;
    if (!turn) throw new DirectorBridgeError('codex_turn', '未能开始这条 Codex 导演指令。');
    const result = (await completed)?.turn;
    if (result?.status !== 'completed')
      throw codexServiceError(result?.error?.codexErrorInfo) || new DirectorBridgeError('codex_turn_failed', 'Codex 导演指令未完成。');
    const item = Array.isArray(result.items) ? result.items.findLast(entry => entry?.type === 'agentMessage') : null;
    if (asset) {
      phase = '转换模型';
      const built = await convert(item?.text || final, creatureOnly, { provider: 'codex', model: running?.model ?? started?.model ?? model,
        apiMs: Math.round(performance.now() - initiated) }, deadline);
      return { ...built, totalMs: Math.round(performance.now() - initiated), ...telemetry() };
    }
    const confirmed = lastAction || lastOutcome;
    const answer = item?.text || final || confirmed?.message || 'Codex 已结束这条指令。';
    const earlier = completedMutations - Number(lastAction?.ok === true);
    const prefix = earlier > 0 ? `此前另有 ${earlier} 项操作已确认。` : '';
    const message = lastAction || confirmed?.ok === false ? prefix + confirmed.message :
      (lastOutcome ? '已查询游戏状态。' : '没有执行游戏操作。') + answer;
    return { ok: confirmed?.ok !== false, message: message.slice(0, 1000), ...(confirmed?.status && { status: confirmed.status }),
      ...telemetry() };
  } catch (error) {
    if (asset && deadline.aborted && !(error instanceof DirectorBridgeError))
      error = new DirectorBridgeError('codex_timeout', 'Codex 建模超时。');
    if (confirmedAction) {
      const earlier = completedMutations - Number(confirmedAction.ok);
      const prefix = earlier > 0 ? `此前另有 ${earlier} 项操作已确认。` : '';
      const suffix = uncertainMutation ? ' 后续操作未确认，请先查看游戏状态。' : '';
      return { ok: confirmedAction.ok, message: (prefix + confirmedAction.message + suffix).slice(0, 1000),
        ...(confirmedAction.status && { status: confirmedAction.status }), ...telemetry(true) };
    }
    if (error?.code === 'codex_timeout' && asset) {
      error = new DirectorBridgeError('codex_timeout', `Codex ${phase}超时。`);
    } else if (error?.code === 'codex_timeout') {
      const detail = uncertainMutation ? '游戏操作未返回确认，请先查看游戏状态。' : '本次未确认任何游戏修改。';
      error = new DirectorBridgeError('codex_timeout', `Codex ${phase}超时。${detail}`);
    } else if (uncertainMutation && error instanceof DirectorBridgeError) {
      error = new DirectorBridgeError(error.code, error.message + ' 游戏操作未返回确认，请先查看游戏状态。');
    }
    if (error instanceof DirectorBridgeError) error.telemetry = telemetry(true);
    throw error;
  } finally { server.close(); }
}

async function serveMcp() {
  const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
  const emit = packet => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...packet }) + '\n');
  let session;
  for await (const line of input) {
    if (!line.trim()) continue;
    if (Buffer.byteLength(line) > maxLine) {
      emit({ id: null, error: { code: -32700, message: 'Request too large.' } });
      continue;
    }
    let message;
    try { message = JSON.parse(line); }
    catch { emit({ id: null, error: { code: -32700, message: 'Parse error.' } }); continue; }
    if (!message || Array.isArray(message) || message.jsonrpc !== '2.0' || typeof message.method !== 'string') {
      emit({ id: null, error: { code: -32600, message: 'Invalid request.' } });
      continue;
    }
    if (message.id === undefined) continue;
    const { id, method, params } = message;
    if (method === 'initialize') {
      const requested = params?.protocolVersion;
      const version = [protocol, '2025-06-18', '2025-03-26', '2024-11-05'].includes(requested) ? requested : protocol;
      emit({ id, result: { protocolVersion: version, capabilities: { tools: {} },
        serverInfo: { name: 'gullsync', version: '1.0.0' } } });
    } else if (method === 'ping') emit({ id, result: {} });
    else if (method === 'tools/list') emit({ id, result: { tools: directorTools } });
    else if (method === 'tools/call') {
      let outcome;
      try {
        session ??= await readSession();
        outcome = await runMcpTool(params?.name, params?.arguments, session);
      } catch (error) { outcome = safeError(error); }
      emit({ id, result: { content: [{ type: 'text', text: JSON.stringify(outcome) }], structuredContent: outcome, isError: !outcome.ok } });
    } else emit({ id, error: { code: -32601, message: 'Method not found.' } });
  }
}

async function main(mode) {
  if (mode === 'mcp' || mode === '--mcp') { await serveMcp(); return; }
  let result;
  try {
    if (mode === 'status') result = await codexStatus();
    else if (mode === 'models') result = await codexModels();
    else if (mode === 'login') result = await codexLogin();
    else if (mode === 'turn' || mode === 'asset') {
      const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
      let received;
      for await (const line of input) {
        if (Buffer.byteLength(line) <= 4096) {
          try { received = JSON.parse(line); }
          catch { /* A malformed request has no valid prompt. */ }
        }
        break;
      }
      input.close();
      result = await requestCodexTurn(received?.prompt, undefined, received?.model, received?.selection,
        mode === 'asset' ? { creatureOnly: received?.creatureOnly } : null, received?.lang === 'en' ? 'en' : 'zh');
    } else result = { ok: false, message: '未知的 Codex 导演模式。', error: 'invalid_mode' };
  } catch (error) { result = safeError(error); }
  process.stdout.write(JSON.stringify(result) + '\n');
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) await main(process.argv[2]);
