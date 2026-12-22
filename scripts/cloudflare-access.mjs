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

// Everything that comes through Cloudflare carries cf-ray, the board's own answers included, so an
// answer of Cloudflare's own has to be told apart by its content. It comes in three forms:
// - JSON with "cloudflare_error": true, for its errors, when the request asks for JSON as ours do;
// - JSON with the application's "aud" and a "ray_id", when Access refuses a request;
// - an HTML page, for either, depending on the request and on the zone's settings. The board's API
//   answers its own errors in JSON, except the app's page for an unhandled error, which is a 500.
function parseJsonObject(text) {
  try {
    const value = JSON.parse(text);
    return value !== null && typeof value === "object" && !Array.isArray(value) ? value : null;
  } catch {
    return null;
  }
}

function isErrorPageStatus(status) {
  return status === 429 || (status >= 502 && status <= 504) || (status >= 520 && status <= 530);
}

// What the status means for this board, in addition to Cloudflare's own explanation of it. The board
// sends a 502 of its own when a sync or a cloud file fails, and Cloudflare may replace that one too.
function errorHint(status) {
  const stopped = " The board may be stopped, or its computer or Cloudflare tunnel may be off.";
  if (status === 502) {
    return `${stopped} If other calls work, the request itself failed, such as a sync or a file from a cloud drive; a failed sync leaves its reason in the project's lastSyncError.`;
  }
  if ([521, 522, 523, 530].includes(status)) return stopped;
  if (status === 504 || status === 524) {
    return " The board may still have carried out the request, so check before sending it again.";
  }
  return "";
}

// With a token set, the wrapper does not follow redirects (it asks fetch for redirect: "manual"):
// every route it calls answers with JSON, so a redirect means the request never reached the board.
// Without a token it follows them, as it always did, so a proxy that redirects still works; a
// request that ends on Cloudflare's sign-in page is recognised by the address it ended at.
// Returns a readable explanation when the response is a redirect, Cloudflare's sign-in page, or
// another answer of Cloudflare's own in place of the board's, otherwise null. body is the response's
// text. The explanation leaves out the redirect's query string and any page of HTML: Cloudflare's
// sign-in link carries a signed token, and neither helps the reader.
export function describeAccessRejection(response, { apiBaseUrl, accessConfigured, body = "" }) {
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

  if (status < 400) return null;

  // Cloudflare marks a security challenge with cf-mitigated. No token passes one, so do not send
  // the reader to check the token.
  if (response.headers.has("cf-mitigated")) {
    return `A Cloudflare security rule (bot protection or the firewall) stopped the request before it reached the board (HTTP ${status}). The service token settings are not the cause. Look up the request in the Cloudflare security events for ${apiBaseUrl}, then change or turn off the rule that stopped it.`;
  }

  if (!response.headers.has("cf-ray")) return null;
  const isHtml = (response.headers.get("content-type") || "").toLowerCase().includes("text/html");
  const json = parseJsonObject(body);

  // Cloudflare explains its own errors, a firewall block included, better than the status alone.
  if (json?.cloudflare_error === true) {
    const code = Number.isInteger(json.error_code) && json.error_code !== status ? `, error ${json.error_code}` : "";
    const detail = typeof json.detail === "string" && json.detail ? `: ${json.detail}` : ".";
    return `Cloudflare answered in place of the board at ${apiBaseUrl} (HTTP ${status}${code})${detail}${errorHint(status)}`;
  }

  // An HTML 403 can also be a firewall rule with a page of its own, so name that possibility too.
  if ((status === 401 || status === 403) && (isHtml || (typeof json?.aud === "string" && typeof json.ray_id === "string"))) {
    const check = accessConfigured
      ? `Check that the service token in ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} is current and that the Access application for ${apiBaseUrl} has a Service Auth policy that includes it.`
      : `If ${apiBaseUrl} is behind Cloudflare Access, set ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} to a service token that its Access application allows.`;
    const firewall = isHtml && status === 403 ? " A Cloudflare firewall rule can also answer this way; the security events for that address show whether one did." : "";
    return `Cloudflare refused the request (HTTP ${status}). ${check}${firewall}`;
  }

  if (isHtml && isErrorPageStatus(status)) {
    return `Cloudflare answered in place of the board at ${apiBaseUrl} (HTTP ${status}).${errorHint(status)}`;
  }

  return null;
}
