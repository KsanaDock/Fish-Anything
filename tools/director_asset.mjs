import { DirectorBridgeError } from './director_tools.mjs';
import { assetInstructions, scriptPlanSchema } from './prototype_hydrogen.mjs';
import { prepareDirectorMesh } from './director_mesh.mjs';

const creatureBehaviors = ['fish', 'dash', 'bite', 'fly'];
const deliveries = ['front', 'nextcatch', 'flight'];
export const assetTokenBudget = 12288;

export function assetSchema(creatureOnly, strict = false) {
  const behavior = creatureOnly ? creatureBehaviors : [...scriptPlanSchema.properties.behavior.enum, 'fish'];
  const properties = { ...scriptPlanSchema.properties,
    behavior: { type: 'string', enum: behavior }, delivery: { type: 'string', enum: deliveries } };
  if (!strict) return { ...scriptPlanSchema, properties };
  properties.sizeMeters = { type: ['number', 'null'] };
  properties.delivery = { type: ['string', 'null'], enum: [...deliveries, null] };
  return { type: 'object', properties, required: Object.keys(properties), additionalProperties: false };
}

export function buildAssetInstructions(creatureOnly) {
  return assetInstructions + '\n\n' + (creatureOnly
    ? 'This request is in Creature mode. Override the general behavior rules above and choose only fish, dash, bite, or fly. A harmless or ambiguous creature uses fish. Use dash only for ground attacks, bite for leaping or a clearly hostile creature when unspecified, and fly for sustained flight. If an explicit fishing catch would conflict with fly, use fish and nextcatch. Do not turn a creature into a prop, food item, or explosive.\n'
    : 'Use fish for a harmless fish or neutral creature when the user asks for a living animal.\n') +
    'For sustained flight, delivery may be flight or omitted. Return exactly one JSON object with name, behavior, and script, and sizeMeters and delivery when known. Use null for unspecified fields if the schema requires those fields. No Markdown fences or additional explanation.';
}

export function readAssetPrompt(input) {
  const prompt = typeof input === 'string' ? input.trim() : '';
  if (!prompt || prompt.length > 512 || /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u.test(prompt))
    throw new DirectorBridgeError('invalid_prompt', '请输入 1 至 512 个字符的建模描述。');
  return prompt;
}

export async function prepareDirectorAsset(dependencies, converter) {
  let convert;
  try {
    convert = await prepareDirectorMesh(dependencies, converter);
  } catch {
    throw new DirectorBridgeError('asset_runtime_missing', '本机缺少建模转换文件，请安装最新版完整导演包。');
  }

  return async (response, creatureOnly, metadata, signal) => {
    let plan;
    try {
      const text = typeof response === 'string' ? response.trim() : '';
      if (!text || Buffer.byteLength(text, 'utf8') > 128 * 1024) throw new Error();
      const wrapped = /^\x60{3}(?:json)?\s*\r?\n([\s\S]+)\r?\n\x60{3}$/i.exec(text);
      plan = JSON.parse(wrapped ? wrapped[1] : text);
      if (!plan || typeof plan !== 'object' || Array.isArray(plan)) throw new Error();
    } catch { throw new DirectorBridgeError('asset_response_invalid', '所选模型没有返回有效的建模数据。'); }

    if (creatureOnly && (!creatureBehaviors.includes(plan.behavior) || (plan.behavior === 'fly' && plan.delivery === 'nextcatch')))
      plan.behavior = 'fish';
    if (plan.delivery === 'flight') plan.behavior = 'fly';
    let mesh;
    try {
      mesh = await convert(plan, signal);
    } catch (error) {
      signal?.throwIfAborted();
      if (error?.stage === 'validate-plan') throw new DirectorBridgeError('asset_script_invalid', '所选模型未返回可用的建模脚本。');
      if (error?.stage === 'run-script') {
        const failure = error.code === 'SCRIPT_TIMEOUT' ? '建模脚本在本机运行超时。' : '建模脚本未能生成可用的 3D 模型。';
        const line = Number.isSafeInteger(error.line) ? ` 第 ${error.line} 行。` : '';
        throw new DirectorBridgeError('asset_script_failed', failure + line);
      }
      throw new DirectorBridgeError('asset_conversion_failed', '本机无法把这份模型转换成游戏物品。');
    }
    const { model, ...result } = mesh;
    return { ok: true, ...result, ...metadata, modelBase64: model.toString('base64'), modelBytes: model.length,
      message: '已生成游戏模型。', ...(plan.behavior === 'fish' && { behavior: 'fish' }),
      ...(plan.delivery === 'flight' && { delivery: 'flight' }) };
  };
}
