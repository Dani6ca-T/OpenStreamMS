const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const root = path.resolve(__dirname, '..');
const installerRel = 'Core/Installer';
const python = process.env.PYTHON || 'python';

function sha256(buffer) {
  return crypto.createHash('sha256').update(buffer).digest('hex');
}

function snapshot(dir) {
  const files = new Map();
  const walk = (current, rel) => {
    for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
      const full = path.join(current, entry.name);
      const next = rel ? path.posix.join(rel, entry.name) : entry.name;
      if (entry.isDirectory()) walk(full, next);
      else files.set(next, sha256(fs.readFileSync(full)));
    }
  };
  walk(dir, '');
  return files;
}

function copyFile(fromRoot, toRoot, rel) {
  const target = path.join(toRoot, rel);
  fs.mkdirSync(path.dirname(target), { recursive: true });
  fs.copyFileSync(path.join(fromRoot, rel), target);
}

function copyDir(fromRoot, toRoot, rel) {
  const source = path.join(fromRoot, rel);
  for (const entry of fs.readdirSync(source, { withFileTypes: true })) {
    const next = path.posix.join(rel, entry.name);
    if (entry.isDirectory()) copyDir(fromRoot, toRoot, next);
    else copyFile(fromRoot, toRoot, next);
  }
}

function fixture() {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-installer-'));
  copyFile(root, dir, 'tools/generate-installer-locales.py');
  copyFile(root, dir, 'Core/Localization/locales.json');
  for (const rel of [
    'Core/Installer/setup.iss',
    'Core/Installer/theme.iss',
    'Core/Installer/languages.generated.iss',
    'Core/Installer/messages.generated.iss',
  ]) copyFile(root, dir, rel);
  copyDir(root, dir, 'Core/Installer/messages');
  copyDir(root, dir, 'Core/Installer/Languages');
  return dir;
}

function generate(dir) {
  const result = spawnSync(python, ['tools/generate-installer-locales.py'], {
    cwd: dir,
    stdio: 'inherit',
  });
  assert.equal(result.status, 0, 'generator must exit successfully');
}

test('generator preserves setup.iss, theme and [Setup] overrides', () => {
  const dir = fixture();
  try {
    const setupPath = path.join(dir, installerRel, 'setup.iss');
    const before = fs.readFileSync(setupPath);
    generate(dir);
    const after = fs.readFileSync(setupPath);
    assert.deepEqual(after, before, 'setup.iss must not be rewritten');
    const text = after.toString('utf8');
    for (const marker of [
      '#if Ver >= EncodeVer(6, 7, 0)',
      '#include "theme.iss"',
      '#else',
      '#pragma warning "Inno Setup anterior a 6.7: instalador sin tema claro/oscuro ni fondo propio."',
      '#include "languages.generated.iss"',
      '#include "messages.generated.iss"',
      '[Setup]',
      'WizardStyle=modern',
      'SetupIconFile=..\\..\\app.ico',
      '#endif',
    ]) assert.ok(text.includes(marker), 'missing from setup.iss: ' + marker);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('generator keeps the checked-in generated files and all 22 languages', () => {
  const dir = fixture();
  try {
    const before = snapshot(path.join(dir, installerRel));
    const codes = JSON.parse(fs.readFileSync(path.join(dir, 'Core/Localization/locales.json'), 'utf8')).locales;
    generate(dir);
    const after = snapshot(path.join(dir, installerRel));
    assert.deepEqual([...after.keys()].sort(), [...before.keys()].sort(), 'unexpected files created or removed');
    for (const rel of [
      'languages.generated.iss',
      'messages.generated.iss',
      'Languages/EnglishNeutral.isl',
      'Languages/EnglishUS.isl',
    ]) assert.equal(after.get(rel), before.get(rel), rel + ' must stay byte-identical');
    const languages = fs.readFileSync(path.join(dir, installerRel, 'languages.generated.iss'), 'utf8');
    assert.equal((languages.match(/^Name: /gm) || []).length, codes.length, 'one Name line per language');
    const messages = fs.readFileSync(path.join(dir, installerRel, 'messages.generated.iss'), 'utf8');
    const englishKeys = Object.keys(JSON.parse(fs.readFileSync(path.join(root, 'Core/Installer/messages/en.json'), 'utf8')));
    assert.equal((messages.match(/^[^;\r\n][^=\r\n]*=/gm) || []).length, codes.length * englishKeys.length, 'one message line per language and key');
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test('second generator run is idempotent', () => {
  const dir = fixture();
  try {
    generate(dir);
    const first = snapshot(path.join(dir, installerRel));
    generate(dir);
    const second = snapshot(path.join(dir, installerRel));
    assert.deepEqual(second, first, 'second run must not change any installer file');
    assert.deepEqual(fs.readFileSync(path.join(dir, installerRel, 'setup.iss')), fs.readFileSync(path.join(root, installerRel, 'setup.iss')));
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
