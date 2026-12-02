import { readFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { join, resolve } from 'node:path';

const limits = Object.freeze({
  scriptBytes: 64 * 1024,
  memoryBytes: 96 * 1024 * 1024,
  stackBytes: 512 * 1024,
  bridgeChars: 16 * 1024 * 1024,
  vertices: 65_000,
  indices: 300_000,
  magnitude: 1_000_000,
  loadMs: 4_000,
  buildMs: 3_000,
});

const errors = Object.freeze({
  SCRIPT_SYNTAX: 'Three.js 建模脚本为空、过长或语法无效。',
  SCRIPT_ENTRY: '请返回一个同步函数 function buildModel(THREE) { ... }。',
  SCRIPT_RUNTIME: 'Three.js 建模脚本执行失败。',
  SCRIPT_GEOMETRY: 'Three.js 建模结果不是可导出的静态三角网格。',
  SCRIPT_TIMEOUT: 'Three.js 建模执行超时。',
  SCRIPT_BOOTSTRAP: 'Three.js 建模组件初始化失败。',
});

function scriptError(code, line) {
  const error = new Error(errors[code]);
  error.code = code;
  if (Number.isSafeInteger(line) && line > 0) error.line = line;
  return error;
}

function validateFunction(script, parser) {
  if (typeof script !== 'string' || !script.trim() || Buffer.byteLength(script, 'utf8') > limits.scriptBytes) {
    throw scriptError('SCRIPT_SYNTAX');
  }
  let body;
  try {
    body = parser.parse(script, { ecmaVersion: 'latest', sourceType: 'script' }).body
      .filter(node => node.type !== 'EmptyStatement');
  } catch (error) { throw scriptError('SCRIPT_SYNTAX', error?.loc?.line); }
  const declaration = body[0];
  if (body.length !== 1 || declaration.type !== 'FunctionDeclaration' ||
      declaration.id.name !== 'buildModel' || declaration.async || declaration.generator ||
      declaration.params.length !== 1 || declaration.params[0].type !== 'Identifier' ||
      declaration.params[0].name !== 'THREE') {
    throw scriptError('SCRIPT_ENTRY');
  }
  return script.slice(declaration.start, declaration.end);
}

// This function is sent as source to the VM. No host functions or objects cross into it.
function snapshotScene(root, THREE, cap) {
  if (!(root instanceof THREE.Mesh || root instanceof THREE.Group)) {
    throw new Error('Expected a Three.js Mesh or Group.');
  }
  root.updateMatrixWorld(true);
  const meshes = [];
  let vertices = 0;
  let indices = 0;
  let visits = 0;
  const objects = [root];
  const visited = new Set();

  function values(attribute, size, count) {
    if (!attribute || attribute.itemSize !== size || attribute.count !== count) {
      throw new Error('Invalid mesh attribute.');
    }
    const components = ['getX', 'getY', 'getZ', 'getW'];
    const result = new Array(count * size);
    for (let i = 0; i < count; i++) {
      for (let axis = 0; axis < size; axis++) result[i * size + axis] = attribute[components[axis]](i);
    }
    return result;
  }

  function surface(material) {
    if (!(material instanceof THREE.Material) || !(material.color instanceof THREE.Color)) {
      throw new Error('Expected a colored mesh material.');
    }
    if (material.map || material.alphaMap || material.lightMap || material.emissiveMap ||
        material.normalMap || material.bumpMap || material.roughnessMap || material.metalnessMap ||
        material.displacementMap || material.aoMap) {
      throw new Error('Texture maps are not supported in this model output.');
    }
    return {
      color: material.color.toArray(),
      basic: material.isMeshBasicMaterial === true,
      vertexColors: material.vertexColors === true,
      opacity: material.opacity,
      transparent: material.transparent === true,
      doubleSide: material.side === THREE.DoubleSide,
      roughness: material.roughness ?? 1,
      metalness: material.metalness ?? 0,
    };
  }

  function visibleRanges(geometry, materials) {
    const count = geometry.index?.count ?? geometry.attributes.position.count;
    const start = geometry.drawRange.start;
    const end = Math.min(count, start + geometry.drawRange.count);
    if (!Number.isInteger(start) || start < 0 || start > count || !Number.isInteger(end) ||
        end < start || count > cap.indices) throw new Error('Invalid triangle draw range.');
    const ranges = Array.isArray(materials)
      ? geometry.groups
      : [{ start, count: end - start, materialIndex: 0 }];
    const parts = [];
    const list = Array.isArray(materials) ? materials : [materials];
    for (const range of ranges) {
      if (!Number.isInteger(range.start) || !Number.isInteger(range.count) ||
          range.start < 0 || range.count < 0 || !Number.isInteger(range.materialIndex) ||
          range.materialIndex < 0 || range.materialIndex >= list.length) {
        throw new Error('Invalid material group.');
      }
      const material = list[range.materialIndex];
      const first = Math.max(start, range.start);
      const last = Math.min(end, range.start + range.count);
      if (last <= first || material?.visible === false) continue;
      if (first % 3 || last % 3) throw new Error('Expected triangle-aligned material groups.');
      parts.push({ first, last, material: surface(material) });
    }
    return parts;
  }

  while (objects.length) {
    const object = objects.pop();
    if (++visits > cap.vertices || visited.has(object) || !(object instanceof THREE.Object3D)) {
      throw new Error('Invalid or overly complex scene hierarchy.');
    }
    visited.add(object);
    if (object.visible === false) continue;
    for (let child = object.children.length - 1; child >= 0; child--) objects.push(object.children[child]);
    if (!(object instanceof THREE.Mesh)) continue;
    const geometry = object.geometry;
    if (!(geometry instanceof THREE.BufferGeometry) || object.isSkinnedMesh || object.isBatchedMesh ||
        Object.keys(geometry.morphAttributes).length) throw new Error('Expected static BufferGeometry.');
    const position = geometry.getAttribute('position');
    const count = position?.count;
    if (!Number.isInteger(count) || count < 3 || count > cap.vertices) throw new Error('Invalid mesh vertices.');
    const parts = visibleRanges(geometry, object.material);
    if (parts.length === 0) continue;
    const instances = object.isInstancedMesh ? object.count : 1;
    const countIndices = parts.reduce((sum, part) => sum + part.last - part.first, 0);
    if (!Number.isInteger(instances) || instances < 0 ||
        vertices + count * instances > cap.vertices || indices + countIndices * instances > cap.indices) {
      throw new Error('Model exceeds its vertex or triangle budget.');
    }
    if (!instances) continue;
    vertices += count * instances;
    indices += countIndices * instances;
    const positionValues = values(position, 3, count);
    const normal = geometry.getAttribute('normal');
    const color = geometry.getAttribute('color');
    const normals = normal ? values(normal, 3, count) : null;
    const colors = color ? values(color, color.itemSize === 4 ? 4 : 3, count) : null;
    const references = new Array(countIndices);
    const groups = [];
    let offset = 0;
    for (const { first, last, material } of parts) {
      groups.push({ start: offset, count: last - first, material });
      for (let source = first; source < last; source++) {
        references[offset++] = geometry.index ? geometry.index.getX(source) : source;
      }
    }
    const instanceMatrix = object.isInstancedMesh ? new THREE.Matrix4() : null;
    for (let i = 0; i < instances; i++) {
      let matrix = object.matrixWorld;
      let tint = null;
      if (instanceMatrix) {
        object.getMatrixAt(i, instanceMatrix);
        matrix = new THREE.Matrix4().multiplyMatrices(object.matrixWorld, instanceMatrix);
        if (object.instanceColor) {
          const instanceColor = new THREE.Color();
          object.getColorAt(i, instanceColor);
          tint = instanceColor.toArray();
        }
      }
      meshes.push({ matrix: matrix.toArray(), position: positionValues, normals, colors, references, groups, tint });
    }
  }
  if (meshes.length === 0) throw new Error('Model has no visible triangles.');
  return JSON.stringify(meshes);
}

function number(value, min = -limits.magnitude, max = limits.magnitude) {
  if (!Number.isFinite(value) || value < min || value > max) throw new Error('模型包含无效数值。');
  return value;
}

function array(value, size) {
  if (!Array.isArray(value) || value.length !== size) throw new Error('模型几何数据尺寸无效。');
  return value;
}

function attribute(THREE, data, size, count, min, max) {
  const floats = Float32Array.from(array(data, size * count), value => number(value, min, max));
  return new THREE.BufferAttribute(floats, size);
}

function buildSurface(THREE, input, tint) {
  const rgb = array(input.color, 3).map((channel, axis) => number(channel, 0, 16) * (tint?.[axis] ?? 1));
  const options = {
    color: new THREE.Color().setRGB(...rgb),
    opacity: number(input.opacity, 0, 1),
    transparent: input.transparent === true,
    side: input.doubleSide === true ? THREE.DoubleSide : THREE.FrontSide,
    vertexColors: input.vertexColors === true,
  };
  if (input.basic === true) return new THREE.MeshBasicMaterial(options);
  return new THREE.MeshStandardMaterial({
    ...options,
    roughness: number(input.roughness, 0, 1),
    metalness: number(input.metalness, 0, 1),
  });
}

function restoreScene(THREE, meshes) {
  if (!Array.isArray(meshes) || meshes.length === 0 || meshes.length > Math.floor(limits.vertices / 3)) {
    throw new Error('模型没有可用网格。');
  }
  const group = new THREE.Group();
  let vertices = 0;
  let indices = 0;
  for (const source of meshes) {
    const count = source.position.length / 3;
    const countIndices = source.references.length;
    vertices += count;
    indices += countIndices;
    if (!Number.isInteger(count) || count < 3 || vertices > limits.vertices ||
        countIndices < 3 || countIndices % 3 || indices > limits.indices) {
      throw new Error('模型超出顶点或三角面限制。');
    }
    const matrix = array(source.matrix, 16).map(value => number(value));
    const tint = source.tint == null ? null : array(source.tint, 3).map(value => number(value, 0, 16));
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', attribute(THREE, source.position, 3, count));
    if (source.normals !== null) geometry.setAttribute('normal', attribute(THREE, source.normals, 3, count, -16, 16));
    if (source.colors !== null) {
      const size = source.colors.length === count * 4 ? 4 : 3;
      geometry.setAttribute('color', attribute(THREE, source.colors, size, count, 0, 1));
    }
    geometry.setIndex(new THREE.BufferAttribute(Uint32Array.from(array(source.references, countIndices), index => {
      if (!Number.isInteger(index)) throw new Error('模型包含无效三角面索引。');
      return number(index, 0, count - 1);
    }), 1));
    if (source.normals === null) geometry.computeVertexNormals();
    if (!Array.isArray(source.groups) || source.groups.length === 0 || source.groups.length > countIndices / 3) {
      throw new Error('模型没有可用材质。');
    }
    let next = 0;
    const materials = source.groups.map(({ start, count: amount, material }, slot) => {
      if (start !== next || !Number.isInteger(amount) || amount < 3 || amount % 3 || next + amount > countIndices) {
        throw new Error('模型材质的三角面范围无效。');
      }
      geometry.addGroup(start, amount, slot);
      next += amount;
      return buildSurface(THREE, material, tint);
    });
    if (next !== countIndices) throw new Error('模型材质缺少部分三角面。');
    const object = new THREE.Mesh(geometry, materials.length === 1 ? materials[0] : materials);
    object.matrixAutoUpdate = false;
    object.matrix.fromArray(matrix);
    group.add(object);
  }
  return { group, triangles: indices / 3 };
}

function checkedResult(result, code, deadline) {
  if (!result.error) return result.value;
  result.error.dispose();
  // Do not inspect exceptions from the generated program. Properties of thrown
  // objects can run user code, and the values may contain arbitrary text.
  throw scriptError(code !== 'SCRIPT_BOOTSTRAP' && performance.now() >= deadline ? 'SCRIPT_TIMEOUT' : code);
}

export async function buildThreeScene(script, dependencies) {
  let parser;
  let require;
  try {
    require = createRequire(join(resolve(dependencies), 'package.json'));
    parser = require('acorn');
  } catch { throw scriptError('SCRIPT_BOOTSTRAP'); }
  const entry = validateFunction(script, parser);
  let bundle;
  let THREE;
  let runtime;
  try {
    const { getQuickJS } = require('quickjs-emscripten');
    const [quick, threeSource] = await Promise.all([getQuickJS(), readFile(require.resolve('three'), 'utf8')]);
    bundle = threeSource;
    THREE = require('three');
    runtime = quick.newRuntime();
  } catch { throw scriptError('SCRIPT_BOOTSTRAP'); }

  let deadline = performance.now() + limits.loadMs;
  try {
    let context;
    try {
      runtime.setMemoryLimit(limits.memoryBytes);
      runtime.setMaxStackSize(limits.stackBytes);
      runtime.setInterruptHandler(() => performance.now() >= deadline);
      context = runtime.newContext();
    } catch { throw scriptError('SCRIPT_BOOTSTRAP'); }

    // All handles are local to this context and the worker transfers plain data only.
    const handles = [];
    const keep = handle => { handles.push(handle); return handle; };
    const evalCode = (source, file, code) => keep(checkedResult(context.evalCode(source, file), code, deadline));
    const call = (func, args, code) =>
      keep(checkedResult(context.callFunction(func, context.undefined, ...args), code, deadline));
    try {
      const bundled = '(() => {\nconst exports = {};\n' +
        // Three warns on recoverable geometry/material conditions. Drop these
        // messages in the VM so warnings do not fail otherwise valid models.
        'const noop = () => {};\n' +
        'globalThis.console = Object.freeze({ log: noop, info: noop, warn: noop, error: noop, debug: noop });\n' +
        // LoadingManager needs an abort token when Three loads. No host APIs are exposed.
        'class AbortController { constructor() { this.signal = { aborted: false }; } abort() { this.signal.aborted = true; } }\n' +
        bundle + '\nreturn exports;\n})()';
      const three = evalCode(bundled, 'three.cjs', 'SCRIPT_BOOTSTRAP');
      const snapshot = evalCode('(' + snapshotScene.toString() + ')', 'snapshot-scene.js', 'SCRIPT_BOOTSTRAP');
      const caps = evalCode('(' + JSON.stringify(limits) + ')', 'snapshot-limits.js', 'SCRIPT_BOOTSTRAP');

      deadline = performance.now() + limits.buildMs;
      const builder = evalCode('"use strict";\n(' + entry + '\n)', 'build-model.js', 'SCRIPT_SYNTAX');
      const model = call(builder, [three], 'SCRIPT_RUNTIME');
      const result = call(snapshot, [model, three, caps], 'SCRIPT_GEOMETRY');
      try {
        const response = context.getString(result);
        if (response.length > limits.bridgeChars) throw scriptError('SCRIPT_GEOMETRY');
        return restoreScene(THREE, JSON.parse(response));
      } catch { throw scriptError('SCRIPT_GEOMETRY'); }
    } finally {
      for (let i = handles.length - 1; i >= 0; i--) handles[i].dispose();
      context.dispose();
    }
  } finally { runtime.dispose(); }
}
