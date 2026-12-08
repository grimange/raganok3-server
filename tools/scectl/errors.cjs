'use strict';

const exits = Object.freeze({
  usage: 2,
  authentication: 3,
  validation: 4,
  conflict: 5,
  notFound: 6,
  local: 7,
  transport: 8,
});

class CliError extends Error {
  constructor(exit, code, message, details = undefined) {
    super(message);
    this.exit = exit;
    this.diagnostic = { code, message, ...details };
  }
}

const usage = message => new CliError(exits.usage, 'usage', message);
module.exports = { exits, CliError, usage };
