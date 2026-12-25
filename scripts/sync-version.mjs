#!/usr/bin/env node
/**
 * Synchronize version metadata from root `version.json` to generated & manifest files.
 *
 * Usage:
 *   node scripts/sync-version.mjs           # write/update targets
 *   node scripts/sync-version.mjs --check   # verify targets match version.json (CI / quality gate)
 */
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..');
const checkOnly = process.argv.includes('--check');

const versionJsonPath = resolve(root, 'version.json');
if (!existsSync(versionJsonPath)) {
  console.error('Missing root version.json');
  process.exit(1);
}

const meta = JSON.parse(readFileSync(versionJsonPath, 'utf8'));
const productVersion = String(meta.version ?? '').trim();
const pluginSdkApiVersion = Number(meta.pluginSdkApiVersion);
const apiMajorVersion = String(meta.apiMajorVersion ?? '').trim();

if (!/^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(productVersion)) {
  console.error(`Invalid version in version.json: '${productVersion}'`);
  process.exit(1);
}
if (!Number.isInteger(pluginSdkApiVersion) || pluginSdkApiVersion <= 0) {
  console.error(`Invalid pluginSdkApiVersion in version.json: '${meta.pluginSdkApiVersion}'`);
  process.exit(1);
}
if (!apiMajorVersion) {
  console.error('Invalid apiMajorVersion in version.json');
  process.exit(1);
}

const [major, minor] = productVersion.split('-')[0].split('.');
const majorMinorTag = `v${major}.${minor}`;

const normalize = (text) => text.replace(/\r\n/g, '\n');

const driftErrors = [];

function syncTextFile(relPath, nextContent) {
  const absPath = resolve(root, relPath);
  const current = existsSync(absPath) ? normalize(readFileSync(absPath, 'utf8')) : null;
  const expected = normalize(nextContent);
  if (current === expected) {
    return false;
  }
  if (checkOnly) {
    driftErrors.push(`${relPath} is out of sync with version.json (or was manually modified). Run: node scripts/sync-version.mjs`);
    return false;
  }
  mkdirSync(dirname(absPath), { recursive: true });
  writeFileSync(absPath, expected, 'utf8');
  console.log(`Updated ${relPath}`);
  return true;
}

// 1. frontend/src/generated/version.generated.ts
const generatedTs = [
  '/**',
  ' * AUTO-GENERATED FILE — DO NOT EDIT MANUALLY.',
  ' * Source: version.json',
  ' * Generator: scripts/sync-version.mjs',
  ' */',
  `export const GENERATED_APP_VERSION = ${JSON.stringify(productVersion)} as const;`,
  `export const GENERATED_PLUGIN_SDK_API_VERSION = ${pluginSdkApiVersion} as const;`,
  `export const GENERATED_API_MAJOR_VERSION = ${JSON.stringify(apiMajorVersion)} as const;`,
  ''
].join('\n');
syncTextFile('frontend/src/generated/version.generated.ts', generatedTs);

// 2. frontend/package.json ("version" field)
const frontendPkgPath = resolve(root, 'frontend/package.json');
if (existsSync(frontendPkgPath)) {
  const rawPkg = readFileSync(frontendPkgPath, 'utf8');
  const pkg = JSON.parse(rawPkg);
  if (pkg.version !== productVersion) {
    if (checkOnly) {
      driftErrors.push(`frontend/package.json version is '${pkg.version}', expected '${productVersion}'. Run: node scripts/sync-version.mjs`);
    } else {
      const updatedPkg = rawPkg.replace(
        /("version"\s*:\s*")[^"]*(")/,
        `$1${productVersion}$2`
      );
      if (updatedPkg === rawPkg) {
        pkg.version = productVersion;
        writeFileSync(frontendPkgPath, `${JSON.stringify(pkg, null, 2)}\n`, 'utf8');
      } else {
        writeFileSync(frontendPkgPath, updatedPkg, 'utf8');
      }
      console.log(`Updated frontend/package.json -> ${productVersion}`);
    }
  }
}

// 3. contracts/api-required-endpoints.json & contracts/api-route-inventory.json ("version" field)
for (const rel of ['contracts/api-required-endpoints.json', 'contracts/api-route-inventory.json']) {
  const abs = resolve(root, rel);
  if (!existsSync(abs)) continue;
  const raw = readFileSync(abs, 'utf8');
  const parsed = JSON.parse(raw);
  if (parsed.version !== majorMinorTag) {
    if (checkOnly) {
      driftErrors.push(`${rel} version is '${parsed.version}', expected '${majorMinorTag}'. Run: node scripts/sync-version.mjs`);
    } else {
      const updated = raw.replace(
        /("version"\s*:\s*")[^"]*(")/,
        `$1${majorMinorTag}$2`
      );
      writeFileSync(abs, updated, 'utf8');
      console.log(`Updated ${rel} -> ${majorMinorTag}`);
    }
  }
}

// 4. frontend/src/generated/openapi.json ("info.version" field)
const openapiPath = resolve(root, 'frontend/src/generated/openapi.json');
if (existsSync(openapiPath)) {
  const rawOpenapi = readFileSync(openapiPath, 'utf8');
  const spec = JSON.parse(rawOpenapi);
  if (spec.info && spec.info.version !== productVersion) {
    if (checkOnly) {
      driftErrors.push(`frontend/src/generated/openapi.json info.version is '${spec.info.version}', expected '${productVersion}'. Run: node scripts/sync-version.mjs`);
    } else {
      const updatedOpenapi = rawOpenapi.replace(
        /("info"\s*:\s*\{[\s\S]*?"version"\s*:\s*")[^"]*(")/,
        `$1${productVersion}$2`
      );
      writeFileSync(openapiPath, updatedOpenapi, 'utf8');
      console.log(`Updated frontend/src/generated/openapi.json -> ${productVersion}`);
    }
  }
}

if (driftErrors.length > 0) {
  for (const err of driftErrors) {
    console.error(`VERSION SYNC ERROR: ${err}`);
  }
  process.exit(1);
}

console.log(`Version sync ${checkOnly ? 'check ' : ''}passed (${productVersion}, SDK API v${pluginSdkApiVersion}).`);
