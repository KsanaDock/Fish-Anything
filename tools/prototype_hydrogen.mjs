import { createRequire } from 'node:module';
import { readFile, writeFile } from 'node:fs/promises';
import { Agent, request } from 'node:https';
import { dirname, resolve, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const model = 'gemini-4-hydrogen';
const modelUrl = 'https://generativelanguage.googleapis.com/v1beta/models/' + model + ':generateContent';
const behaviors = Object.freeze(['prop', 'food', 'explosion', 'dash', 'bite', 'fly']);
const deliveries = Object.freeze(['front', 'nextcatch']);
const minSizeMeters = 0.05;
const maxSizeMeters = 50;
const maxScriptBytes = 64 * 1024;
export const assetInstructions = `Create one complete low-poly 3D game asset from the player's description.
Return a short Chinese name, a behavior, and a JavaScript source string called script.
Set sizeMeters and delivery only under the rules below; otherwise omit those optional fields.

The script must declare exactly one entry point: function buildModel(THREE) { /* ... */ }
It must synchronously return a complete THREE.Mesh or THREE.Group. THREE contains the core Three.js
geometry and material API. For combined shapes, add the meshes to a Group. BufferGeometryUtils and
geometry.merge are unavailable. Write ordinary self-contained JavaScript inside the function, with loops,
helper functions, reusable meshes, custom indexed BufferGeometry and mathematical construction as useful.
Use geometry appropriate to this design, such as shaped cross sections, extrusion, lathe, or hand-authored
topology. Form the main silhouettes with purpose-built geometry when simple solids would look disconnected.
For a vehicle, shape the chassis or hull before adding functional details. For a character, shape the face
and body so the expression and pose stay readable from several angles. Build the requested object fully.

Use Y up, X width, and face +Z. Keep the asset near the origin and its dimensions balanced. Use matte opaque
material colors or vertex colors, with visible contrasts and deliberate details. Use indexed triangles and
keep polygon counts suitable for a real-time low-poly game. The output is a static mesh asset. Do not use
textures, loaders, images, imports, browser or Node APIs, randomness, timers, Markdown or prose in script.

Choose one native game behavior:
- prop: ordinary solid object. Choose this for scenery, appearance-only requests, or unclear behavior.
- food: the player can eat the item, e.g. 可以吃的电饭煲.
- explosion: the item explodes after a fuse is lit (点燃引线后爆炸), e.g. 会爆炸的电饭煲, 炸弹, or 会炸的鱼.
- dash: the creature chases or charges targets along the ground, e.g. 走路追人并攻击, 贴地冲向玩家.
- bite: the creature hops or leaps at targets and damages them on contact, e.g. 跳起来扑咬玩家.
- fly: the object itself stays airborne and flies, e.g. 生成一个在天上飞的超人 or 让它在空中盘旋.
The requested interaction takes priority over the object's appearance and a creature's usual behavior.
Use bite when the jump itself is the attack, even if the creature walks first; use dash for a ground
attack such as 沿地面直线冲撞玩家 or 只走路追人. Merely jumping in place, walking, or being alive is
insufficient to infer an attack. A clearly hostile living enemy with no attack detail, e.g. 一只僵尸,
can use bite. Respect explicit harmless or decorative requests: 不会攻击的僵尸, 僵尸雕塑, 普通电饭煲 and
长得像炸弹但不会爆炸的摆件 use prop. Use fly for explicit sustained flight only. 空投一个超人, 跳起来扑人的
怪物, 发射一枚炮弹, and 一架静态飞机模型 retain their applicable non-flight behavior. An object's usual
ability to fly or a one-off airborne trajectory is insufficient. When uncertain, choose prop.
The game applies the behavior.

Set sizeMeters to the intended in-game longest dimension in meters. Honor explicit object dimensions:
50米的商业客机 → 50, 12米 → 12, 60厘米长 → 0.6, 长3米宽2米 → 3. Use the object's dimension rather than
its spawn altitude or distance. For a clear scale comparison, estimate a plausible longest dimension:
像房子那么大的苹果 → about 8, 手掌大小的鱼 → about 0.15. With no given size, use a sensible real-world
scale for a recognizable object, e.g. 电饭煲 → about 0.4, an adult humanoid or zombie → about 1.6,
an apple → about 0.1. Omit sizeMeters only when a useful estimate is genuinely unclear or the stated
size is outside ${minSizeMeters}–${maxSizeMeters} meters. The game applies sizeMeters; write geometry
at ordinary working scale and preserve the proportions.

Set delivery to nextcatch only if the player explicitly asks to receive the object as a fishing catch:
下一竿钓上来, 让它当我下一次钓获, or 把这只苹果放进钓获队列. An explicit fishing-catch request overrides
flight since the game cannot attach a flying object to the rod. For 下一竿钓到一个会飞的超人 use nextcatch
and prop unless a different compatible behavior is explicitly requested.
Set front only for explicit placement or dropping, e.g. 放在我面前, 在我眼前直接出现, 空投, or 从头顶掉下来.
For ordinary sustained flight, return fly and omit delivery. Describing its flight path, e.g. 让超人在我面前飞
or 从我头顶飞过, is not a front placement request. Describing the model, mentioning fishing, or using a
generic verb such as 生成 does not specify delivery.`;

const simpleShapes = {
  box: ['BoxGeometry', 3, []],
  sphere: ['SphereGeometry', 1, [16, 8]],
  cylinder: ['CylinderGeometry', 3, [16]],
  cone: ['ConeGeometry', 2, [16]],
  torus: ['TorusGeometry', 2, [8, 14]],
  dodecahedron: ['DodecahedronGeometry', 1, []],
};

export const scriptPlanSchema = {
  type: 'object',
  properties: {
    name: { type: 'string' },
    behavior: { type: 'string', enum: behaviors },
    sizeMeters: { type: 'number' },
    delivery: { type: 'string', enum: deliveries },
    script: { type: 'string' },
  },
  required: ['name', 'behavior', 'script'],
};

const limits = {
  BoxGeometry: [[0.001, 4], [0.001, 4], [0.001, 4]],
  SphereGeometry: [[0.001, 4], [3, 24, true], [2, 16, true]],
  CylinderGeometry: [[0, 4], [0, 4], [0.001, 4], [3, 24, true]],
  ConeGeometry: [[0.001, 4], [0.001, 4], [3, 24, true]],
  TorusGeometry: [[0.001, 4], [0.001, 2], [3, 16, true], [3, 32, true]],
  DodecahedronGeometry: [[0.001, 4]],
};

function validNumbers(values, bounds) {
  return Array.isArray(values) && values.length === bounds.length &&
    values.every((n, i) => {
      const [min, max, integer] = bounds[i];
      return Number.isFinite(n) && n >= min && n <= max && (!integer || Number.isInteger(n));
    });
}

function parseScript(script) {
  if (typeof script !== 'string' || script.length > 32_000) throw new Error('Invalid script size.');
  const lines = script.trim().split(/\r?\n/).filter(line => line.trim().length !== 0);
  if (lines.length < 6 || lines.length > 64) throw new Error('Expected 6–64 parts.');
  return lines.map((line, index) => {
    const call = /^\s*part\((.*)\);\s*$/.exec(line);
    if (!call) throw new Error(`Line ${index + 1} is outside the scene language.`);
    const args = JSON.parse('[' + call[1] + ']');
    const [shape, geometry, position, rotation, scale, color] = args;
    if (args.length !== 6 || typeof shape !== 'string' || !Object.hasOwn(limits, shape) ||
        !validNumbers(geometry, limits[shape]) ||
        (shape === 'CylinderGeometry' && geometry[0] === 0 && geometry[1] === 0) ||
        !validNumbers(position, Array(3).fill([-4, 4])) ||
        !validNumbers(rotation, Array(3).fill([-7, 7])) ||
        !validNumbers(scale, Array(3).fill([0.001, 4])) ||
        typeof color !== 'string' || !/^#[0-9a-f]{6}$/i.test(color)) {
      throw new Error(`Invalid geometry or transform on line ${index + 1}.`);
    }
    return { shape, geometry, position, rotation, scale, color };
  });
}

function parseIdentity(plan) {
  const cleaned = typeof plan?.name === 'string'
    ? plan.name.replace(/[<>\p{Cc}\p{Cf}\p{Zl}\p{Zp}\ufffd]/gu, ' ').slice(0, 32).trim() : '';
  const name = cleaned.replace(/[\uD800-\uDBFF]$/u, '') || 'AI 道具';
  const behavior = behaviors.includes(plan?.behavior) ? plan.behavior : 'prop';
  return { name, behavior };
}

export function parseGeneratedScript(plan) {
  const script = typeof plan?.script === 'string' ? plan.script.trim() : '';
  if (!script || Buffer.byteLength(script, 'utf8') > maxScriptBytes) {
    throw Object.assign(new Error('Missing or oversized procedural model source.'), { code: 'PLAN_SCRIPT_SIZE' });
  }
  const metadata = parseIdentity(plan);
  const size = plan.sizeMeters;
  if (Number.isFinite(size) && size >= minSizeMeters && size <= maxSizeMeters) metadata.sizeMeters = size;
  if (deliveries.includes(plan.delivery)) metadata.delivery = plan.delivery;
  return { ...metadata, script };
}

export function parseProp(plan) {
  const { name, behavior } = parseIdentity(plan);
  // Older saved prototypes can still be replayed without another model request.
  if (typeof plan?.script === 'string' && plan.parts === undefined) return { name, behavior, parts: parseScript(plan.script) };
  if (!Array.isArray(plan?.parts) || plan.parts.length < 1 || plan.parts.length > 64) {
    throw Object.assign(new Error('Invalid scene part count.'), { code: 'PLAN_PART_COUNT' });
  }
  const parts = plan.parts.map(normalizePart).filter(Boolean);
  if (!parts.length) throw Object.assign(new Error('Plan has no usable geometry.'), { code: 'PLAN_PART_ARGS' });
  return { name, behavior, parts };
}

function bounded(numbers, count, min, max) {
  if (!Array.isArray(numbers) || numbers.length !== count || !numbers.every(Number.isFinite)) return null;
  return numbers.map(n => Math.max(min, Math.min(max, n)));
}

function normalizePart(part) {
  if (!part || typeof part.g !== 'string' || !Object.hasOwn(simpleShapes, part.g)) return null;
  const [shape, count, segments] = simpleShapes[part.g];
  const geometry = bounded(part.a, count, 0.001, 4);
  if (!geometry) return null;
  if (part.g === 'cylinder') {
    for (let i = 0; i < 2; i++) if (part.a[i] === 0 && part.a[1 - i] > 0) geometry[i] = 0;
  }
  if (part.g === 'torus') geometry[1] = Math.min(geometry[1], 2);
  const position = bounded(part.p, 3, -4, 4);
  if (!position) return null;
  const rotation = bounded(part.r, 3, -7, 7) ?? [0, 0, 0];
  const scale = bounded(part.s, 3, 0.001, 4) ?? [1, 1, 1];
  let color = typeof part.c === 'string' ? part.c.trim().replace(/^#/, '') : '';
  if (/^[0-9a-f]{3}$/i.test(color)) color = [...color].map(digit => digit + digit).join('');
  if (!/^[0-9a-f]{6}$/i.test(color)) color = 'b0bec5';
  return { shape, geometry: [...geometry, ...segments], position, rotation, scale, color: '#' + color };
}

function makeAgent(dependencies) {
  const address = process.env.GULLSYNC_HYDROGEN_PROXY?.trim();
  const options = { keepAlive: true, maxSockets: 2, rejectUnauthorized: true };
  if (!address) return new Agent(options);
  const proxy = new URL(address);
  if (proxy.protocol !== 'http:' || !['127.0.0.1', '[::1]'].includes(proxy.hostname) ||
      !proxy.port || proxy.username || proxy.password || proxy.search || proxy.hash || proxy.pathname !== '/') {
    throw new Error('Expected an explicit loopback HTTP proxy address with a port.');
  }
  const require = createRequire(join(dependencies, 'package.json'));
  const { HttpsProxyAgent } = require('https-proxy-agent');
  return new HttpsProxyAgent(proxy, options);
}

function googleConnection(dependencies) {
  const agent = makeAgent(dependencies);
  const key = (process.env.GEMINI_API_KEY || process.env.GOOGLE_API_KEY ||
    process.env.GOOGLE_GENERATIVE_AI_API_KEY)?.trim();
  if (key) return { agent, url: modelUrl, headers: async () => ({ 'x-goog-api-key': key }), provider: 'Gemini Developer API' };
  const project = process.env.VERTEX_PROJECT?.trim();
  const account = process.env.GOOGLE_CREDENTIALS_JSON?.trim();
  if (!project || !/^[a-z0-9-]+$/i.test(project) || !account) {
    throw new Error('No Gemini key or Vertex service account is configured in the current process.');
  }
  const require = createRequire(join(dependencies, 'package.json'));
  const { GoogleAuth } = require('google-auth-library');
  let credentials;
  try {
    credentials = JSON.parse(account.startsWith('{') ? account : Buffer.from(account, 'base64').toString('utf8'));
  } catch {
    throw new Error('Invalid Vertex service-account JSON.');
  }
  if (credentials.type !== 'service_account' || !credentials.client_email || !credentials.private_key) {
    throw new Error('Expected Vertex service-account credentials.');
  }
  const auth = new GoogleAuth({
    credentials: {
      type: 'service_account', client_email: credentials.client_email,
      private_key: credentials.private_key, private_key_id: credentials.private_key_id,
    },
    scopes: ['https://www.googleapis.com/auth/cloud-platform'],
    clientOptions: { transporterOptions: { agent, timeout: 15000, retry: false, maxRedirects: 0 } },
  });
  return {
    agent,
    url: `https://aiplatform.googleapis.com/v1beta1/projects/${project}/locations/global/publishers/google/models/${model}:generateContent`,
    vertexClient: () => auth.getClient(),
    provider: 'Vertex AI',
  };
}

function requestJson(connection, headers, body, signal) {
  const json = JSON.stringify(body);
  const timeout = AbortSignal.timeout(90_000);
  return new Promise((resolve, reject) => {
    const outgoing = request(connection.url, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'content-length': Buffer.byteLength(json), ...headers },
      agent: connection.agent,
      rejectUnauthorized: true,
      signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    }, response => {
      const chunks = [];
      let length = 0;
      response.on('error', reject);
      response.on('data', chunk => {
        length += chunk.length;
        if (length > 256 * 1024) {
          const error = new Error('Google API reply is too large.');
          reject(error);
          outgoing.destroy(error);
          return;
        }
        chunks.push(chunk);
      });
      response.on('end', () => {
        try { resolve([response.statusCode, JSON.parse(Buffer.concat(chunks).toString('utf8'))]); }
        catch { reject(new Error('Google API reply is not JSON.')); }
      });
    });
    outgoing.on('error', reject);
    outgoing.end(json);
  });
}

export function createGoogleGenerator(dependencies) {
  const connection = googleConnection(dependencies);
  return (prompt, signal) => generate(connection, prompt, signal);
}

const directorInstructions = `Interpret a command for a two-player fishing videogame. Return only the JSON action.
Never invent a target or action. Interpret Chinese and English. An object generation, sky drop, or request
to fish something out is not a director action. Do not treat quoting or describing a command as a request.
Go moves Self, Teammate, All, or Boat to Teammate, Boat, Boss, Island, NextIsland, or Aim. Self is the caller.
DuelStart begins a pistol duel, DuelStop ends it. Head equips a named head for Self, Teammate, or All.
Weapon gives the caller one stock pistol, optionally with requested cosmetic appearance. BossSkin only changes
the current boss appearance. BossSupport sends one helper against the current boss according to game rules.
Use None when unsupported or unclear. All actions other than Go and Head use Self.
Only Go has a destination. Set appearance to the explicit cosmetic name or null. Set create only when that
cosmetic may be generated if it isn't cached. Do not output explanations or coordinates.`;
const directorSchema = {
  type: 'object',
  properties: {
    action: { type: 'string', enum: ['None', 'Go', 'DuelStart', 'DuelStop', 'Head', 'Weapon', 'BossSkin', 'BossSupport'] },
    subject: { type: 'string', enum: ['Self', 'Teammate', 'All', 'Boat'] },
    destination: { anyOf: [{ type: 'string', enum: ['Teammate', 'Boat', 'Boss', 'Island', 'NextIsland', 'Aim'] }, { type: 'null' }] },
    appearance: { anyOf: [{ type: 'string' }, { type: 'null' }] },
    create: { type: 'boolean' },
  },
  required: ['action', 'subject', 'destination', 'appearance', 'create'],
};

export function createDirectorClassifier(dependencies) {
  const connection = googleConnection(dependencies);
  return async (prompt, signal) => {
    const { plan } = await generate(connection, prompt, signal, directorInstructions, directorSchema, 384);
    return plan;
  };
}

async function generate(connection, prompt, signal, instruction = assetInstructions, schema = scriptPlanSchema, tokenLimit = 12288) {
  const started = performance.now();
  const body = {
      systemInstruction: { parts: [{ text: instruction }] },
      contents: [{ role: 'user', parts: [{ text: prompt }] }],
      generationConfig: {
        thinkingConfig: { thinkingLevel: 'LOW' },
        maxOutputTokens: tokenLimit,
        responseMimeType: 'application/json',
        responseJsonSchema: schema,
      },
  };
  let status, payload;
  if (connection.vertexClient) {
    let client;
    try {
      client = await connection.vertexClient();
      if (!(await client.getAccessToken()).token) throw new Error('Vertex OAuth returned no access token.');
    } catch (error) {
      error.stage = 'oauth';
      throw error;
    }
    signal?.throwIfAborted();
    try {
      const response = await client.request({
        url: connection.url, method: 'POST', data: body, agent: connection.agent,
        timeout: 90000, retry: false, maxRedirects: 0, validateStatus: () => true, signal,
      });
      status = response.status;
      payload = response.data;
    } catch (error) {
      error.stage = 'transport';
      throw error;
    }
  } else {
    const headers = await connection.headers();
    signal?.throwIfAborted();
    [status, payload] = await requestJson(connection, headers, body, signal);
  }
  if (status < 200 || status >= 300) {
    const error = new Error(`Google API HTTP ${status}.`);
    error.stage = 'google-status';
    error.upstreamStatus = status;
    if (status === 400 && /schema|grammar|constraint/i.test(payload?.error?.message ?? '')) error.code = 'SCHEMA_REJECTED';
    throw error;
  }
  const candidate = payload.candidates?.[0];
  if (candidate?.finishReason !== 'STOP' || !Array.isArray(candidate.content?.parts)) {
    const error = new Error('Google API did not return a complete model plan.');
    error.stage = 'missing-plan';
    error.usage = payload.usageMetadata;
    throw error;
  }
  const raw = candidate.content.parts.filter(part => !part.thought && typeof part.text === 'string')
    .map(part => part.text).join('');
  let plan;
  try { plan = JSON.parse(raw); }
  catch (error) {
    error.stage = 'parse-plan';
    error.usage = payload.usageMetadata;
    throw error;
  }
  return {
    plan,
    metrics: { model, provider: connection.provider, modelVersion: payload.modelVersion, apiMs: Math.round(performance.now() - started), usage: payload.usageMetadata },
  };
}

export async function exportGlb(name, parts, output, dependencies = output) {
  const require = createRequire(join(dependencies, 'package.json'));
  const THREE = await import(new URL('./three.module.js', pathToFileURL(require.resolve('three'))));
  const { GLTFExporter } = await import(pathToFileURL(require.resolve('three/addons/exporters/GLTFExporter.js')));
  globalThis.FileReader ??= class {
    readAsArrayBuffer(blob) {
      blob.arrayBuffer().then(value => {
        this.result = value;
        this.onloadend();
      }).catch(() => this.onerror?.());
    }
  };
  const group = new THREE.Group();
  group.name = name;
  let triangles = 0;
  const materials = new Map();
  for (const part of parts) {
    const geometry = new THREE[part.shape](...part.geometry);
    triangles += (geometry.index?.count ?? geometry.attributes.position.count) / 3;
    if (triangles > 15000) throw new Error('Model exceeds 15,000 triangles.');
    const color = part.color.toLowerCase();
    if (!materials.has(color)) materials.set(color, new THREE.MeshStandardMaterial({
      color, flatShading: true, metalness: 0, roughness: 0.85,
    }));
    const mesh = new THREE.Mesh(geometry, materials.get(color));
    mesh.position.fromArray(part.position);
    mesh.rotation.set(...part.rotation);
    mesh.scale.fromArray(part.scale);
    group.add(mesh);
  }
  const bounds = new THREE.Box3().setFromObject(group);
  group.position.sub(bounds.getCenter(new THREE.Vector3()));
  const glb = await new GLTFExporter().parseAsync(group, { binary: true });
  await writeFile(join(output, 'prop.glb'), Buffer.from(glb));
  return { parts: parts.length, triangles, glbBytes: glb.byteLength };
}

async function main() {
  const [directory, prompt, planFile] = process.argv.slice(2);
  if (!directory || !prompt) throw new Error('Usage: node prototype_hydrogen.mjs OUTPUT PROMPT [SAVED_PLAN_JSON]');
  const output = resolve(directory);
  const { plan, metrics } = planFile
    ? { plan: JSON.parse(await readFile(planFile, 'utf8')), metrics: { source: 'saved-plan' } }
    : await createGoogleGenerator(resolve(dirname(fileURLToPath(import.meta.url)), '../../ksanadock-ai'))(prompt);
  const legacy = planFile && (Array.isArray(plan?.parts) || /^\s*part\(/.test(plan?.script ?? ''));
  const parsed = legacy ? parseProp(plan) : parseGeneratedScript(plan);
  const { name, behavior, sizeMeters, delivery } = parsed;
  const savedPlan = legacy
    ? (plan.parts !== undefined ? { name, behavior, parts: plan.parts } : { name, behavior, script: plan.script })
    : parsed;
  await writeFile(join(output, 'plan.json'), JSON.stringify(savedPlan, null, 2) + '\n', 'utf8');
  const started = performance.now();
  const mesh = legacy ? await exportGlb(name, parsed.parts, output)
    : await (await import('./three_script_export.mjs')).exportScriptGlb(name, parsed.script, output, output);
  const result = { name, behavior, sizeMeters, delivery, prompt, ...metrics, ...mesh, glbMs: Math.round(performance.now() - started) };
  await writeFile(join(output, 'report.json'), JSON.stringify(result, null, 2) + '\n', 'utf8');
  console.log(JSON.stringify(result));
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  main().catch(error => {
    // OAuth and transport errors can carry request context; print only known diagnostics.
    console.error(error.upstreamStatus ? `Google API HTTP ${error.upstreamStatus}.` : 'Hydrogen prototype failed.');
    process.exitCode = 1;
  });
}
