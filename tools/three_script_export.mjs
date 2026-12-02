import { execFile } from 'node:child_process';
import { readFile, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { promisify } from 'node:util';
import { buildThreeScene } from './three_script_runtime.mjs';

const runProcess = promisify(execFile);
const scriptFile = 'mesh-script.json';
const childFlag = '--mesh-child';
const childEnvironment = Object.fromEntries(
  ['SystemRoot', 'WINDIR', 'TEMP', 'TMP'].filter(name => process.env[name]).map(name => [name, process.env[name]]),
);

function scriptFailure(value, fallback) {
  const code = typeof value?.code === 'string' && /^SCRIPT_[A-Z_]{1,24}$/.test(value.code) ? value.code : fallback;
  const line = Number.isInteger(value?.line) && value.line > 0 && value.line <= 65536 ? value.line : undefined;
  return { code, line };
}

export async function writeSceneGlb(group, output, dependencies) {
  const require = createRequire(join(dependencies, 'package.json'));
  const { GLTFExporter } = await import(pathToFileURL(require.resolve('three/addons/exporters/GLTFExporter.js')));
  globalThis.FileReader ??= class {
    readAsArrayBuffer(blob) {
      blob.arrayBuffer().then(value => {
        this.result = value;
        this.onloadend();
      }).catch(error => this.onerror?.(error));
    }
  };
  const glb = await new GLTFExporter().parseAsync(group, { binary: true });
  await writeFile(join(output, 'prop.glb'), Buffer.from(glb));
  return glb.byteLength;
}

export async function exportScriptGlb(name, script, output, dependencies, signal) {
  signal?.throwIfAborted();
  await writeFile(join(output, scriptFile), JSON.stringify({ name, script }), 'utf8');
  try {
    const { stdout } = await runProcess(process.execPath, [
      '--max-old-space-size=192', fileURLToPath(import.meta.url), childFlag, output, dependencies,
    ], { cwd: output, env: childEnvironment, timeout: 12_000, maxBuffer: 16 * 1024, windowsHide: true, signal });
    const result = JSON.parse(stdout);
    if (!Number.isSafeInteger(result.triangles) || result.triangles < 1 ||
        !Number.isSafeInteger(result.glbBytes) || result.glbBytes < 20) throw new Error('Invalid mesh export result.');
    return result;
  } catch (cause) {
    signal?.throwIfAborted();
    let failure;
    try { failure = JSON.parse(cause.stderr ?? ''); } catch { /* A stopped child may have no diagnostic. */ }
    const error = new Error('The model script could not produce an exportable mesh.');
    error.stage = 'run-script';
    Object.assign(error, scriptFailure(failure, cause.killed ? 'SCRIPT_TIMEOUT' : 'SCRIPT_EXECUTION'));
    throw error;
  }
}

async function runChild(output, dependencies) {
  const { name, script } = JSON.parse(await readFile(join(output, scriptFile), 'utf8'));
  const { group, triangles } = await buildThreeScene(script, dependencies);
  group.name = name;
  const require = createRequire(join(dependencies, 'package.json'));
  const THREE = require('three');
  const bounds = new THREE.Box3().setFromObject(group);
  const size = bounds.getSize(new THREE.Vector3());
  const span = Math.max(size.x, size.y, size.z);
  if (!(span > 0) || !Number.isFinite(span)) throw new Error('Empty bounds.');
  // Center and normalize before the converter checks node coordinates. The game applies the requested size.
  const scale = 1 / span;
  group.scale.multiplyScalar(scale);
  group.position.sub(bounds.getCenter(new THREE.Vector3())).multiplyScalar(scale);
  const glbBytes = await writeSceneGlb(group, output, dependencies);
  process.stdout.write(JSON.stringify({ triangles, glbBytes }));
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  const [mode, output, dependencies] = process.argv.slice(2);
  if (mode === childFlag && output && dependencies) {
    runChild(resolve(output), resolve(dependencies)).catch(error => {
      process.stderr.write(JSON.stringify(scriptFailure(error, 'SCRIPT_EXPORT')));
      process.exitCode = 1;
    });
  } else {
    process.exitCode = 1;
  }
}
