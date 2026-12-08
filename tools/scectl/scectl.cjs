'use strict';

const { parseArgs } = require('node:util');
const { commands, schemaRange } = require('./commands.cjs');
const { connect, sessionCookie } = require('./client.cjs');
const { CliError, exits, usage } = require('./errors.cjs');

const flags = {
  url: 'Dedicated panel root URL on 127.0.0.1 or [::1], or SCECTL_URL.',
  session: 'Private panel session file, or SCECTL_SESSION.',
  version: 'Manifest schema version.',
  section: 'Filter fields by section label.',
  id: 'Exact catalogue ID or new pack ID.',
  kind: 'Catalogue kind reported by capabilities.',
  query: 'Name fragment or exact numeric ID.',
  npc: 'Restrict interaction lookup to an NPC template.',
  file: 'Input UTF-8 manifest file, or - for stdin.',
  out: 'Create a new output file.',
  revision: 'Immutable revision ID.',
  slot: 'Pack slot name.',
  base: 'Explicit parent revision ID.',
  remove: 'Remove the named slot from the candidate.',
  'expect-sha256': 'Digest of the slot in the base revision. Omit only when creating an absent slot.',
  branch: 'Allow an intentional child of a historical base.',
  before: 'Exclusive history cursor.',
  from: 'Before revision ID.',
  to: 'After revision ID.',
  details: 'Include exact manifest texts for the selected slot.',
  'dry-run': 'Validate and report the intended change without writing it.',
  'expect-selected': 'Selection you inspected before scheduling the release.',
  apply: 'Explicitly schedule the release for the next restart.',
};

function optionName(spec) {
  return /[!?]$/.test(spec) ? spec.slice(0, -1) : spec;
}

function help(names) {
  return {
    usage: 'scectl COMMAND [OPTIONS]',
    commands: names.map(name => {
      const [description, specs] = commands[name];
      return { name, description, options: specs.map(spec => ({
        name: '--' + optionName(spec), required: spec.endsWith('!'), value: !spec.endsWith('?'),
        description: flags[optionName(spec)],
      })) };
    }),
    connection: { '--url': flags.url, '--session': flags.session },
    exitCodes: { success: 0, ...exits },
  };
}

function integer(value, name, min, max = Number.MAX_SAFE_INTEGER) {
  if (!/^(0|[1-9][0-9]*)$/.test(value) || !Number.isSafeInteger(Number(value))
      || Number(value) < min || Number(value) > max) throw usage(`Provide --${name} as an integer from ${min} to ${max}.`);
  return Number(value);
}

function options(args, specs, name, needsPanel) {
  const accepted = Object.fromEntries(specs.map(spec => [optionName(spec), { type: spec.endsWith('?') ? 'boolean' : 'string' }]));
  if (needsPanel || name.startsWith('auth ')) Object.assign(accepted, { url: { type: 'string' }, session: { type: 'string' } });
  let parsed;
  try {
    parsed = parseArgs({ args, options: accepted, tokens: true });
  } catch (error) {
    throw usage(error.message);
  }
  const { values, tokens } = parsed;
  if (new Set(tokens.map(token => token.name)).size !== tokens.length) throw usage('Each option may appear only once.');
  for (const spec of specs)
    if (spec.endsWith('!') && !parsed.values[optionName(spec)]) throw usage(`Provide --${optionName(spec)}.`);
  for (const key of ['revision', 'base', 'before', 'from', 'to', 'expect-selected'])
    if (values[key] !== undefined) values[key] = integer(values[key], key, 0);
  if (values.version !== undefined) values.version = integer(values.version, 'version', schemaRange.min, schemaRange.max);
  if (values.npc !== undefined) values.npc = integer(values.npc, 'npc', 1, 2147483647);
  if (name === 'catalogue inspect') values.id = integer(values.id, 'id', 1);
  const slug = name === 'pack create' ? values.id : values.slot;
  if (slug !== undefined && !/^[a-z][a-z0-9-]{0,63}$/.test(slug)) throw usage('Use an ID or slot with 1 to 64 lowercase letters, digits or hyphens starting with a letter.');
  if (values['expect-sha256'] !== undefined && !/^[a-f0-9]{64}$/.test(values['expect-sha256']))
    throw usage('Provide --expect-sha256 as 64 lowercase hexadecimal digits.');
  return values;
}

async function run(args) {
  if (args.length === 0 || args[0] === '--help' || args[0] === 'help') return help(Object.keys(commands));
  if (args.length === 1 && args[0] === '--version') return { version: 1 };
  const name = Object.hasOwn(commands, args[0]) ? args[0] : args.slice(0, 2).join(' ');
  const [description, specs, action, needsPanel] = Object.hasOwn(commands, name) ? commands[name] : [];
  if (!description) throw usage('Unknown command. Run scectl --help.');
  const params = args.slice(name.split(' ').length);
  if (params.length === 1 && params[0] === '--help') return help([name]);
  const opts = options(params, specs, name, needsPanel);
  if (!needsPanel) return action(opts);
  const { client, path } = await connect(opts);
  try {
    client.admin(path ? await client.session() : await client.login());
    return await action(opts, client);
  } finally {
    if (!path && client.cookies.has(sessionCookie)) await client.logout().catch(() => {});
  }
}

run(process.argv.slice(2)).then(
  result => process.stdout.write(JSON.stringify({ ok: true, result }) + '\n'),
  error => {
    const failure = error instanceof CliError ? error : new CliError(exits.local,
      typeof error.code === 'string' ? error.code : 'local-error', 'The operation could not be completed locally.');
    process.stdout.write(JSON.stringify({ ok: false, diagnostics: [failure.diagnostic] }) + '\n');
    process.exitCode = failure.exit;
  },
);
