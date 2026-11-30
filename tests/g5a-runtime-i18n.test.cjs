const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..');
const localesDir = path.join(root, 'Services/Localization/Locales');
const locales = ['bg','cs','de','en','en_GB','en_US','es','fr','hu','it','ja','ko','pl','pt','pt_BR','ru','sv','tr','uk','vi','zh','zh_TW'];
const keys = [
  'audioMuter.coInitializeFailed', 'audioMuter.noSessionsFound', 'audioMuter.persistentThreadEnded',
  'audioMuter.persistentThreadStarted', 'audioMuter.sessionsMuted', 'audioMuter.sessionsMutedOnAttempt',
  'audioMuter.tryMuteFailed', 'audioRelay.invalidBlock', 'audioRelay.invalidHeader',
  'audioRelay.noOutputDevice', 'audioRelay.operationFailed', 'audioRelay.playing',
  'audioRelay.sending', 'compositeAudio.forwardFailed', 'compositeAudio.forwarded',
  'compositeInput.deleteFailed', 'compositeInput.routeFailed', 'compositeInput.routed',
  'compositeInput.writeFailed', 'inputRelay.createFailed', 'inputRelay.invalidBatch',
  'inputRelay.invalidHeader', 'inputRelay.started',
].sort();
const files = [
  'Services/Audio/AudioRelay.cs',
  'Services/Input/InputRelay.cs',
  'Services/Session/AudioSessionMuter.cs',
  'Core/Api/StreamSessionService.CompositeAudio.cs',
  'Core/Api/StreamSessionService.CompositeInput.cs',
];

const catalogs = Object.fromEntries(locales.map(locale => [
  locale,
  JSON.parse(fs.readFileSync(path.join(localesDir, locale + '.json'), 'utf8')),
]));

const placeholders = value => [...value.matchAll(/\{([^{}]+)\}/g)]
  .map(match => /^\d+(?::[^}]*)?$/.test(match[1]) ? 'arg:' + match[1].split(':')[0] : 'raw:' + match[1])
  .sort();

test('G5a audio and input runtime keys exist in every locale', () => {
  for (const locale of locales) {
    const table = catalogs[locale];
    for (const key of keys) {
      assert.equal(typeof table[key], 'string', locale + ':' + key);
      assert.ok(table[key].trim().length > 0, locale + ':' + key);
      assert.deepEqual(placeholders(table[key]), placeholders(catalogs.en[key]), locale + ':' + key);
    }
  }
});

test('G5a regional catalogs inherit their parent values', () => {
  const parents = { en_GB: 'en', en_US: 'en', pt_BR: 'pt', zh_TW: 'zh' };
  for (const [locale, parent] of Object.entries(parents)) {
    for (const key of keys) assert.equal(catalogs[locale][key], catalogs[parent][key], locale + ':' + key);
  }
});

test('G5a runtime keys are referenced exactly once in the changed C# files', () => {
  const refs = [];
  for (const file of files) {
    const source = fs.readFileSync(path.join(root, file), 'utf8');
    for (const match of source.matchAll(/BackendText\.Get\(\s*"([^"]+)"/g)) refs.push(match[1]);
  }
  assert.deepEqual(refs.slice().sort(), keys);
  assert.equal(new Set(refs).size, keys.length);
});