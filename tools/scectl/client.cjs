'use strict';

const { CliError, exits, usage } = require('./errors.cjs');
const { readSession } = require('./files.cjs');

const defaultUrl = 'http://127.0.0.1:15381';
const root = '/api/admin/content';
const sessionCookie = 'ro3p_session';

function loopbackUrl(input) {
  let url;
  try {
    url = new URL(input);
  } catch {
    throw usage('Use an absolute desktop panel URL.');
  }
  if (!['http:', 'https:'].includes(url.protocol) || !['127.0.0.1', '[::1]'].includes(url.hostname)
    || url.username || url.password || url.pathname !== '/' || url.search || url.hash)
    throw usage('Use the root URL of the dedicated panel on 127.0.0.1 or [::1].');
  return url.origin;
}

function panelError(status, data) {
  const message = typeof data?.error === 'string' ? data.error : `The desktop panel returned HTTP ${status}.`;
  if (status === 401 || status === 403 || status === 429)
    return new CliError(exits.authentication, 'panel-access', message, { status });
  if (status === 404) return new CliError(exits.notFound, 'not-found', message, { status });
  if (status === 409 || message.startsWith('Publication changed.'))
    return new CliError(exits.conflict, 'stale-selection', message, { status });
  return new CliError(exits.validation, 'panel-refused', message, { status });
}

function unknownMutation(details) {
  return new CliError(exits.transport, 'mutation-unconfirmed',
    'The server may have committed this operation. Inspect status and revision history before retrying.', details);
}

class PanelClient {
  constructor(url) {
    this.url = loopbackUrl(url);
    this.cookies = new Map();
  }

  async request(path, body, mutation) {
    const headers = { Accept: 'application/json', 'User-Agent': 'scectl/1' };
    if (this.cookies.size)
      headers.Cookie = [...this.cookies].map(([name, value]) => `${name}=${value}`).join('; ');
    if (body !== undefined) {
      headers.Origin = this.url;
      headers['Content-Type'] = 'application/json';
      headers['X-CSRF-Token'] = this.csrf;
    }
    let response, data;
    try {
      response = await fetch(this.url + path, {
        method: body === undefined ? 'GET' : 'POST', headers,
        body: body === undefined ? undefined : JSON.stringify(body),
        redirect: 'error', signal: AbortSignal.timeout(30_000),
      });
      data = await response.json();
    } catch {
      if (mutation) throw unknownMutation(mutation);
      throw new CliError(exits.transport, 'panel-unavailable', 'Could not read a response from the dedicated desktop panel.');
    }
    if (response.status >= 500) {
      if (mutation) throw unknownMutation(mutation);
      throw new CliError(exits.transport, 'panel-unavailable', 'The desktop panel could not finish the request.', { status: response.status });
    }
    if (!response.ok) throw panelError(response.status, data);
    this.applyCookies(response);
    return data;
  }

  applyCookies(response) {
    for (const setCookie of response.headers.getSetCookie()) {
      const match = /^(ro3p_(?:session|visitor))=([a-zA-Z0-9_-]*);/.exec(setCookie);
      if (match?.[2]) this.cookies.set(match[1], match[2]);
      else if (match) this.cookies.delete(match[1]);
    }
  }

  async session() {
    const state = await this.request('/api/session');
    this.csrf = state.csrf;
    return state;
  }

  async login() {
    const account = process.env.SCECTL_ACCOUNT;
    const password = process.env.SCECTL_PASSWORD;
    if (!account || !password)
      throw new CliError(exits.authentication, 'credentials-required', 'Set SCECTL_ACCOUNT and SCECTL_PASSWORD or use a session file.');
    await this.session();
    let state = await this.request('/api/login', { account, password });
    if (state.twoFactor) {
      const code = process.env.SCECTL_OTP;
      if (!code) throw new CliError(exits.authentication, 'otp-required', 'Supply a current panel code in SCECTL_OTP.');
      this.csrf = state.csrf;
      state = await this.request('/api/login/2fa', { challenge: state.challenge, code });
    }
    this.csrf = state.csrf;
    return state;
  }

  admin(state) {
    if (!state.account || state.role !== 'admin')
      throw new CliError(exits.authentication, 'admin-required', 'Sign in as an authorized desktop panel Admin with any required second factor.');
    if (!state.crf)
      throw new CliError(exits.notFound, 'managed-content-disabled', 'Enable managed SCE on this isolated desktop panel.');
  }

  content(path = '', body, mutation) {
    return this.request(root + path, body, mutation);
  }

  logout() {
    return this.request('/api/logout', {});
  }
}

async function connect(opts) {
  const client = new PanelClient(opts.url ?? process.env.SCECTL_URL ?? defaultUrl);
  const path = opts.session ?? process.env.SCECTL_SESSION;
  if (path) {
    const state = await readSession(path);
    if (state.url !== client.url) throw new CliError(exits.authentication, 'session-origin', 'The session belongs to a different panel URL.');
    client.cookies.set(sessionCookie, state.cookie);
  }
  return { client, path };
}

module.exports = { connect, defaultUrl, PanelClient, sessionCookie, unknownMutation };
