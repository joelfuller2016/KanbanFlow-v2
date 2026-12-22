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

export const CF_ACCESS_CLIENT_ID_ENV = "KANBANFLOW_CF_ACCESS_CLIENT_ID";
export const CF_ACCESS_CLIENT_SECRET_ENV = "KANBANFLOW_CF_ACCESS_CLIENT_SECRET";

// Header values must be visible ASCII. Checked here so a bad value is reported by name, instead
// of fetch() rejecting it with a message that quotes the value itself.
const HEADER_VALUE = /^[\x21-\x7e]+$/;

function envValue(env, name) {
  return typeof env[name] === "string" ? env[name].trim() : "";
}

// Reads the token once, at startup. Returns { configured, headers, error }:
// - neither variable set: not configured, no headers, no error;
// - both set and valid: configured, with the two CF-Access-* headers;
// - anything else: not configured, and an error that names the variable at fault, never its value.
export function readCloudflareAccess(env = process.env) {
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

// The wrapper does not follow redirects (it asks fetch for redirect: "manual"): every route it
// calls answers with JSON, so a redirect means the request never reached the board. Returns a
// readable explanation when the response is a redirect or a Cloudflare refusal, otherwise null.
// The explanation leaves out the redirect's query string and the page body: Cloudflare's sign-in
// link carries a signed token, and neither helps the reader.
export function describeAccessRejection(response, { apiBaseUrl, accessConfigured }) {
  const status = response.status;

  if (status >= 300 && status < 400) {
    const location = response.headers.get("location") || "";
    let target = null;
    try {
      target = location ? new URL(location, `${apiBaseUrl}/`) : null;
    } catch {
      target = null;
    }

    if (target && isCloudflareAccessHost(target.hostname)) {
      return accessConfigured
        ? `Cloudflare Access did not accept the service token set in ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV}, and sent the request to its sign-in page instead. Check that the token has not expired or been revoked, and that the Access application for ${apiBaseUrl} has a Service Auth policy that includes it.`
        : `${apiBaseUrl} is behind Cloudflare Access, which sent the request to its sign-in page. Set ${CF_ACCESS_CLIENT_ID_ENV} and ${CF_ACCESS_CLIENT_SECRET_ENV} to a Cloudflare Access service token that the board's Access application allows.`;
    }

    const where = target ? `${target.origin}${target.pathname}` : "an address the board did not give";
    return `The board at ${apiBaseUrl} answered with an HTTP ${status} redirect to ${where}. The MCP wrapper does not follow redirects, so set KANBANFLOW_API_URL to the address the board is actually served from.`;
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
