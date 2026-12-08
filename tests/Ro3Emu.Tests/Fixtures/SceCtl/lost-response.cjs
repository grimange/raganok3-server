'use strict';

const fetch = globalThis.fetch;
globalThis.fetch = async (url, options) => {
  const response = await fetch(url, options);
  if (new URL(url).pathname === '/api/admin/content/stage' && options.method === 'POST' && response.ok) {
    const result = await response.clone().json();
    if (result.valid && Number.isSafeInteger(result.revision)) throw new Error('Qualification dropped the committed stage response');
  }
  return response;
};
