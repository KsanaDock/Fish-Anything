import { execFile } from 'node:child_process';
import { access, mkdtemp, readFile, rm, stat } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { parseGeneratedScript } from './prototype_hydrogen.mjs';
import { exportScriptGlb } from './three_script_export.mjs';

const maxModelBytes = 2 * 1024 * 1024;
const maxGlbBytes = 8 * 1024 * 1024;
const runProcess = promisify(execFile);
const directorDirectory = dirname(fileURLToPath(import.meta.url));
const converterEnvironment = Object.fromEntries(
  ['SystemRoot', 'WINDIR', 'TEMP', 'TMP'].filter(key => process.env[key]).map(key => [key, process.env[key]]),
);

function validateModel(model) {
  if (model.length < 12 || model.length > maxModelBytes || model.toString('ascii', 0, 4) !== 'GUL1') {
    throw new Error('The converted mesh is not a supported GUL1 model.');
  }
  const vertices = model.readUInt32LE(4);
  const indices = model.readUInt32LE(8);
  if (vertices < 3 || vertices > 65_000 || indices < 3 || indices > 300_000 || indices % 3 !== 0 ||
      12 + 16 * vertices + 4 * indices !== model.length) throw new Error('The converted mesh has invalid dimensions.');
}

export async function prepareDirectorMesh(dependencies = directorDirectory, converter = join(dependencies, 'AssetConverter.exe')) {
  dependencies = resolve(dependencies);
  converter = resolve(converter);
  try {
    const require = createRequire(join(dependencies, 'package.json'));
    await access(converter);
    require.resolve('acorn');
    require.resolve('three');
    require.resolve('three/addons/exporters/GLTFExporter.js');
    await require('quickjs-emscripten').getQuickJS();
  } catch (cause) {
    throw Object.assign(new Error('The bundled modeling runtime is unavailable.', { cause }), {
      code: 'ASSET_RUNTIME_UNAVAILABLE',
    });
  }

  return async (plan, signal) => {
    signal?.throwIfAborted();
    let parsed;
    try { parsed = parseGeneratedScript(plan); }
    catch (error) {
      error.stage = 'validate-plan';
      throw error;
    }
    const { script, ...metadata } = parsed;
    const workRoot = resolve(tmpdir());
    const work = await mkdtemp(join(workRoot, 'gullsync-director-mesh-'));
    try {
      const glbStart = performance.now();
      const mesh = await exportScriptGlb(metadata.name, script, work, dependencies, signal);
      const glbMs = Math.round(performance.now() - glbStart);
      if (mesh.glbBytes > maxGlbBytes) throw new Error('The generated GLB exceeds the size limit.');
      signal?.throwIfAborted();

      const convertStart = performance.now();
      const modelFile = join(work, 'prop.gull');
      await runProcess(converter, ['model', join(work, 'prop.glb'), modelFile], {
        cwd: work, env: converterEnvironment, timeout: 12_000, maxBuffer: 64 * 1024, windowsHide: true, signal,
      });
      if ((await stat(modelFile)).size > maxModelBytes) throw new Error('The generated GUL1 exceeds the size limit.');
      const model = await readFile(modelFile);
      validateModel(model);
      return { ...metadata, model, triangles: mesh.triangles, glbMs, convertMs: Math.round(performance.now() - convertStart) };
    } catch (error) {
      signal?.throwIfAborted();
      error.stage ??= 'mesh-conversion';
      throw error;
    } finally {
      if (dirname(work) === workRoot) await rm(work, { recursive: true, force: true }).catch(() => {});
    }
  };
}
