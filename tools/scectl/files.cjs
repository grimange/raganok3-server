'use strict';

const { createHash, randomUUID } = require('node:crypto');
const { constants } = require('node:fs');
const { link, open, unlink } = require('node:fs/promises');
const { dirname, join } = require('node:path');
const { CliError, exits } = require('./errors.cjs');

const maxManifestBytes = 1024 * 1024;
const decoder = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true });
const sha256 = text => createHash('sha256').update(text, 'utf8').digest('hex');

async function boundedText(stream, maxBytes) {
  const chunks = [];
  let length = 0;
  for await (const chunk of stream) {
    length += chunk.length;
    if (length > maxBytes) throw new CliError(exits.local, 'file-too-large', `Input exceeds ${maxBytes} bytes.`);
    chunks.push(chunk);
  }
  try {
    return decoder.decode(Buffer.concat(chunks, length));
  } catch {
    throw new CliError(exits.local, 'invalid-utf8', 'Input must be UTF-8 text.');
  }
}

async function readManifest(path) {
  if (path === '-') return boundedText(process.stdin, maxManifestBytes);
  const file = await open(path, constants.O_RDONLY | constants.O_NONBLOCK);
  try {
    if (!(await file.stat()).isFile()) throw new CliError(exits.local, 'invalid-file', 'Manifest input must be a regular file.');
    return await boundedText(file.createReadStream({ autoClose: false }), maxManifestBytes);
  } finally {
    await file.close();
  }
}

async function readSession(path) {
  const file = await open(path, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
  try {
    const stat = await file.stat();
    if (!stat.isFile() || stat.uid !== process.getuid() || (stat.mode & 0o077) !== 0)
      throw new CliError(exits.authentication, 'unsafe-session-file', 'Use an owner-only regular session file created by scectl.');
    const value = await boundedText(file.createReadStream({ autoClose: false }), 4096);
    try {
      const session = JSON.parse(value);
      if (typeof session.url === 'string' && typeof session.cookie === 'string'
        && /^[a-zA-Z0-9_-]{1,64}$/.test(session.cookie)) return session;
    } catch (error) {
      if (!(error instanceof SyntaxError || error instanceof TypeError)) throw error;
    }
    throw new CliError(exits.authentication, 'invalid-session-file', 'Use a session file created by scectl auth login.');
  } finally {
    await file.close();
  }
}

async function writeExclusive(path, text) {
  const temp = join(dirname(path), `.scectl-${randomUUID()}`);
  const file = await open(temp, 'wx', 0o600);
  try {
    try {
      await file.writeFile(text);
    } finally {
      await file.close();
    }
    await link(temp, path);
  } finally {
    await unlink(temp).catch(error => {
      if (error.code !== 'ENOENT') throw error;
    });
  }
}

function inspectManifest(text) {
  let manifest;
  try {
    manifest = JSON.parse(text);
  } catch {
    throw new CliError(exits.validation, 'invalid-json', 'The manifest is not valid JSON.');
  }
  if (manifest === null || typeof manifest !== 'object' || Array.isArray(manifest))
    throw new CliError(exits.validation, 'invalid-manifest', 'The manifest must be a JSON object.');
  return { sha256: sha256(text), manifest };
}

module.exports = { readManifest, readSession, writeExclusive, inspectManifest, sha256 };
