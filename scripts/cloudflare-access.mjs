// Optional Cloudflare Access service-token support for the stdio MCP wrapper (mcp-server.mjs).
//
// A board published behind Cloudflare Access refuses requests that carry no Access credentials.
// Cloudflare answers them with a redirect to its sign-in page, which a JSON client cannot follow,
// so the wrapper used to fail with nothing more than "fetch failed" or a page of HTML. A
// Cloudflare Access service token lets a non-browser client through. Set both variables and the
// wrapper sends the token on every request it makes, to the REST API and to the native /mcp
// endpoint alike:
//
//   KANBANFLOW_CF_ACCESS_CLIENT_ID      the service token's Client ID
//   KANBANFLOW_CF_ACCESS_CLIENT_SECRET  the service token's Client Secret
//
// Leave both unset for a board that is not behind Cloudflare Access (the local default).
// The values only ever go into request headers. They are never logged or echoed in an error.
// The token is sent only over HTTPS, or to this computer (loopback), so it never crosses a
// network in clear text. With a token set the wrapper never follows a redirect, because fetch
// would send the token's headers on to whatever address the redirect names.

export const CF_ACCESS_CLIENT_ID_ENV = "KANBANFLOW_CF_ACCESS_CLIENT_ID";
export const CF_ACCESS_CLIENT_SECRET_ENV = "KANBANFLOW_CF_ACCESS_CLIENT_SECRET";

// Header values must be visible ASCII. Checked here so a bad value is reported by name, instead
// of fetch() rejecting it with a message that quotes the value itself.
const HEADER_VALUE = /^[\x21-\x7e]+$/;

function envValue(env, name) {
  return typeof env[name] === "string" ? env[name].trim() : "";
}

// True when a token may be sent to this board address: HTTPS, or plain HTTP to this computer.
export function isSafeTokenTransport(apiBaseUrl) {
  let url;
  try {
    url = new URL(apiBaseUrl);
  } catch {
    return false;
  }
  if (url.protocol === "https:") return true;
  if (url.protocol !== "http:") return false;
  const host = url.hostname.toLowerCase();
  return host === "localhost" || host === "[::1]" || /^127(\.\d{1,3}){3}$/.test(host);
}

// Reads the token once, at startup. Returns { configured, headers, error }:
// - neither variable set: not configured, no headers, no error;
// - both set and valid, and the board address is HTTPS or this computer: configured, with the two
//   CF-Access-* headers;
// - anything else: not configured, and an error that names the variable at fault, never its value.
// apiBaseUrl is the board address the token would go to; leave it out to check the token alone.
export function readCloudflareAccess(env = process.env, apiBaseUrl = undefined) {
  const clientId = envValue(env, CF_ACCESS_CLIENT_ID_ENV);
  const clientSecret = envValue(env, CF_ACCESS_CLIENT_SECRET_ENV);

  if (!clientId && !clientSecret) {
    return { configured: false, headers: {}, error: null };
  }
  if (!clientId || !clientSecret) {
    const [present, missing] = clientId
      ? [CF_ACCESS_CLIENT_ID_ENV, CF_ACCESS_CLIENT_SECRET_ENV]
      : [CF_ACCESS_CLIENT_SECRET_ENV, CF_ACCESS_CLIENT_ID_ENV];
    return {
      configured: false,
      headers: {},
      error: `${present} is set but ${missing} is not. Set both to send a Cloudflare Access service token, or neither.`
    };
  }
  for (const [name, value] of [[CF_ACCESS_CLIENT_ID_ENV, clientId], [CF_ACCESS_CLIENT_SECRET_ENV, clientSecret]]) {
    if (!HEADER_VALUE.test(value)) {
      return {
        configured: false,
        headers: {},
        error: `${name} contains characters that cannot be sent in an HTTP header. Copy the value again from Cloudflare.`
      };
    }
  }
  if (apiBaseUrl !== undefined && !isSafeTokenTransport(apiBaseUrl)) {
    return {
      configured: false,
      headers: {},
      error: `KANBANFLOW_API_URL is not an https:// address, so the Cloudflare Access service token in ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} would cross the network in clear text. Set KANBANFLOW_API_URL to the board's https:// address. Nothing is sent until then.`
    };
  }
  return {
    configured: true,
    headers: { "CF-Access-Client-Id": clientId, "CF-Access-Client-Secret": clientSecret },
    error: null
  };
}

function isCloudflareAccessHost(hostname) {
  const host = hostname.toLowerCase();
  return host === "cloudflareaccess.com" || host.endsWith(".cloudflareaccess.com");
}

// With a token set, the wrapper does not follow redirects (it asks fetch for redirect: "manual"):
// every route it calls answers with JSON, so a redirect means the request never reached the board.
// Without a token it follows them, as it always did, so a proxy that redirects still works; a
// request that ends on Cloudflare's sign-in page is recognised by the address it ended at.
// Returns a readable explanation when the response is a redirect, Cloudflare's sign-in page
// or a Cloudflare refusal, otherwise null. The explanation leaves out the redirect's query string
// and the page body: Cloudflare's sign-in link carries a signed token, and neither helps the reader.
export function describeAccessRejection(response, { apiBaseUrl, accessConfigured }) {
  const status = response.status;

  if (response.redirected && response.url) {
    let landed = null;
    try {
      landed = new URL(response.url);
    } catch {
      landed = null;
    }
    if (landed && isCloudflareAccessHost(landed.hostname)) {
      return `${apiBaseUrl} is behind Cloudflare Access, which sent the request to its sign-in page. Set ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} to a Cloudflare Access service token that the board's Access application allows.`;
    }
  }

  if (status >= 300 && status < 400) {
    const location = response.headers.get("location") || "";
    let target = null;
    try {
      // A relative Location is relative to the address that was requested, not to the base URL.
      target = location ? new URL(location, response.url || `${apiBaseUrl}/`) : null;
    } catch {
      target = null;
    }

    if (target && isCloudflareAccessHost(target.hostname)) {
      return accessConfigured
        ? `Cloudflare Access did not accept the service token set in ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV}, and sent the request to its sign-in page instead. Check that the token has not expired or been revoked, and that the Access application for ${apiBaseUrl} has a Service Auth policy that includes it.`
        : `${apiBaseUrl} is behind Cloudflare Access, which sent the request to its sign-in page. Set ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} to a Cloudflare Access service token that the board's Access application allows.`;
    }

    const where = target ? `${target.origin}${target.pathname}` : "an address the board did not give";
    return accessConfigured
      ? `The board at ${apiBaseUrl} answered with an HTTP ${status} redirect to ${where}. With a Cloudflare Access service token set, the MCP wrapper does not follow redirects, so that the token is never sent to another address. Set KANBANFLOW_API_URL to the address the board is actually served from.`
      : `The board at ${apiBaseUrl} answered with an HTTP ${status} redirect to ${where}. The MCP wrapper could not follow it. Set KANBANFLOW_API_URL to the address the board is actually served from.`;
  }

  // Cloudflare's own refusal is an HTML page sent through its edge (cf-ray). The board's API
  // answers 401 and 403 with JSON, so those still reach the caller unchanged.
  if ((status === 401 || status === 403)
      && response.headers.has("cf-ray")
      && (response.headers.get("content-type") || "").toLowerCase().includes("text/html")) {
    return accessConfigured
      ? `Cloudflare refused the request (HTTP ${status}). Check that the service token in ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} is current and that the Access application for ${apiBaseUrl} has a Service Auth policy that includes it.`
      : `Cloudflare refused the request (HTTP ${status}). If ${apiBaseUrl} is behind Cloudflare Access, set ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} to a service token that its Access application allows.`;
  }

  return null;
}
