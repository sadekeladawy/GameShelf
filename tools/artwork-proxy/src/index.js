/**
 * GameShelf Artwork Proxy — Minimal Cloudflare Worker
 *
 * Keeps the SteamGridDB API key exclusively on the server (Worker secret `SGDB_KEY`)
 * so public client builds ship with zero embedded keys.
 *
 * Allowed endpoints (GET only):
 *   - /search?term=...
 *   - /grids/game/{id}?dimensions=600x900,342x482
 *   - /heroes/game/{id}
 *   - /igdb?title=...  (holds Twitch/IGDB credentials as Worker secrets `IGDB_CLIENT_ID`, `IGDB_CLIENT_SECRET`)
 *
 * Features:
 *   - 24-hour Cloudflare Edge caching (`Cache-Control: public, max-age=86400, s-maxage=86400`)
 *   - Per-IP rate limiting (Workers Rate Limiting binding when configured, plus per-isolate fallback)
 *   - CORS-free JSON responses only (no Access-Control-Allow-* headers)
 *   - Zero logging of user data, IPs, or search terms
 */

const SGDB_API_BASE = "https://www.steamgriddb.com/api/v2";
const TWITCH_TOKEN_URL = "https://id.twitch.tv/oauth2/token";
const IGDB_API_BASE = "https://api.igdb.com/v4";
const CACHE_TTL_SECONDS = 86400; // 24 hours
const DEFAULT_RATE_LIMIT_PER_MINUTE = 60;
const RATE_WINDOW_MS = 60_000;
const ALLOWED_DIMENSIONS = new Set(["600x900", "342x482"]);

// Per-isolate sliding window fallback rate limiter (Map<ip, number[] timestamps>)
const ipBuckets = new Map();
// Per-isolate cached Twitch OAuth2 bearer token for IGDB
let cachedIgdbToken = { token: "", expiresAtMs: 0 };

function escapeApicalypseString(value) {
  return String(value || "").replace(/\\/g, "\\\\").replace(/"/g, '\\"');
}

async function getIgdbAccessToken(env) {
  const clientId = (env.IGDB_CLIENT_ID || "").trim();
  const clientSecret = (env.IGDB_CLIENT_SECRET || "").trim();
  if (!clientId || !clientSecret) {
    return null;
  }

  const now = Date.now();
  if (cachedIgdbToken.token && cachedIgdbToken.expiresAtMs > now + 60_000) {
    return { clientId, accessToken: cachedIgdbToken.token };
  }

  const tokenUrl = `${TWITCH_TOKEN_URL}?client_id=${encodeURIComponent(clientId)}&client_secret=${encodeURIComponent(clientSecret)}&grant_type=client_credentials`;
  const resp = await fetch(tokenUrl, { method: "POST" });
  if (!resp.ok) {
    return null;
  }

  const data = await resp.json();
  if (!data?.access_token) {
    return null;
  }

  const expiresInSec = Number(data.expires_in) || 3600;
  cachedIgdbToken = {
    token: String(data.access_token),
    expiresAtMs: now + Math.max(300, expiresInSec - 120) * 1000,
  };
  return { clientId, accessToken: cachedIgdbToken.token };
}

async function handleIgdbRoute(url, env, ctx) {
  const title = (url.searchParams.get("title") || "").trim();
  if (!title || title.length > 140) {
    return jsonResponse({ success: false, error: "Invalid title parameter" }, 400);
  }
  for (const key of url.searchParams.keys()) {
    if (key !== "title") {
      return jsonResponse({ success: false, error: "Unsupported query parameter" }, 400);
    }
  }

  const cache = typeof caches !== "undefined" ? caches.default : null;
  const cacheKey = new Request(
    `https://gameshelf-artwork-proxy.internal/v1/igdb?title=${encodeURIComponent(title.toLowerCase())}`,
    { method: "GET" }
  );
  if (cache) {
    const cached = await cache.match(cacheKey);
    if (cached) return cached;
  }

  let auth;
  try {
    auth = await getIgdbAccessToken(env);
  } catch {
    return jsonResponse({ success: false, error: "IGDB auth unavailable" }, 502);
  }
  if (!auth) {
    return jsonResponse({ success: false, error: "IGDB proxy not configured" }, 503);
  }

  const safeTitle = escapeApicalypseString(title);
  const gamesQuery = `search "${safeTitle}"; fields id,name,genres.name,themes.name,game_modes.name,keywords.name,first_release_date; limit 8;`;

  let gamesResp;
  try {
    gamesResp = await fetch(`${IGDB_API_BASE}/games`, {
      method: "POST",
      headers: {
        "Client-ID": auth.clientId,
        Authorization: `Bearer ${auth.accessToken}`,
        Accept: "application/json",
        "Content-Type": "text/plain",
        "User-Agent": "GameShelf-ArtworkProxy/1.6",
      },
      body: gamesQuery,
    });
  } catch {
    return jsonResponse({ success: false, error: "IGDB upstream unavailable" }, 502);
  }

  if (gamesResp.status === 429) {
    return jsonResponse({ success: false, error: "IGDB rate limited" }, 429, { "Retry-After": "3" });
  }
  if (!gamesResp.ok) {
    return jsonResponse({ success: false, error: "IGDB upstream error" }, 502);
  }

  let games = [];
  try {
    games = await gamesResp.json();
    if (!Array.isArray(games)) games = [];
  } catch {
    return jsonResponse({ success: false, error: "Invalid IGDB payload" }, 502);
  }

  let timeToBeats = [];
  const ids = games.map((g) => Number(g?.id)).filter((id) => Number.isInteger(id) && id > 0);
  if (ids.length > 0) {
    try {
      const ttbResp = await fetch(`${IGDB_API_BASE}/game_time_to_beats`, {
        method: "POST",
        headers: {
          "Client-ID": auth.clientId,
          Authorization: `Bearer ${auth.accessToken}`,
          Accept: "application/json",
          "Content-Type": "text/plain",
          "User-Agent": "GameShelf-ArtworkProxy/1.6",
        },
        body: `fields game_id,hastily,normally,completely; where game_id = (${ids.join(",")}); limit ${ids.length};`,
      });
      if (ttbResp.ok) {
        const parsed = await ttbResp.json();
        if (Array.isArray(parsed)) timeToBeats = parsed;
      }
    } catch {
      // Optional time-to-beat failure should not drop genre/mode metadata
    }
  }

  const response = jsonResponse(
    { success: true, data: { games, timeToBeats } },
    200,
    { "Cache-Control": `public, max-age=${CACHE_TTL_SECONDS}, s-maxage=${CACHE_TTL_SECONDS}` }
  );

  if (cache && ctx && typeof ctx.waitUntil === "function") {
    ctx.waitUntil(cache.put(cacheKey, response.clone()));
  }

  return response;
}

function jsonResponse(body, status = 200, extraHeaders = {}) {
  const headers = new Headers({
    "Content-Type": "application/json; charset=utf-8",
    "X-Content-Type-Options": "nosniff",
    "Cache-Control": "no-store",
    ...extraHeaders,
  });
  return new Response(typeof body === "string" ? body : JSON.stringify(body), {
    status,
    headers,
  });
}

function getClientIp(request) {
  return (
    request.headers.get("CF-Connecting-IP") ||
    request.headers.get("X-Forwarded-For")?.split(",")[0]?.trim() ||
    "unknown"
  );
}

async function checkRateLimit(request, env) {
  const ip = getClientIp(request);

  // Optional Cloudflare Workers Rate Limiting API binding (configured in wrangler.toml)
  if (env.RATE_LIMITER && typeof env.RATE_LIMITER.limit === "function") {
    const outcome = await env.RATE_LIMITER.limit({ key: ip });
    return { allowed: Boolean(outcome?.success), retryAfterSec: 60 };
  }

  const maxPerMin = Number.parseInt(env.RATE_LIMIT_PER_MIN || "", 10) || DEFAULT_RATE_LIMIT_PER_MINUTE;
  const now = Date.now();
  const cutoff = now - RATE_WINDOW_MS;

  // Periodic lightweight cleanup to keep memory bounded
  if (ipBuckets.size > 2000) {
    for (const [key, list] of ipBuckets.entries()) {
      const fresh = list.filter((ts) => ts > cutoff);
      if (fresh.length === 0) ipBuckets.delete(key);
      else ipBuckets.set(key, fresh);
    }
  }

  const timestamps = (ipBuckets.get(ip) || []).filter((ts) => ts > cutoff);
  if (timestamps.length >= maxPerMin) {
    const oldest = timestamps[0];
    const retryAfterSec = Math.max(1, Math.ceil((oldest + RATE_WINDOW_MS - now) / 1000));
    ipBuckets.set(ip, timestamps);
    return { allowed: false, retryAfterSec };
  }

  timestamps.push(now);
  ipBuckets.set(ip, timestamps);
  return { allowed: true, retryAfterSec: 0 };
}

function resolveUpstreamUrl(url) {
  const pathname = url.pathname;

  // 1. GET /search?term=...
  if (pathname === "/search") {
    const term = (url.searchParams.get("term") || "").trim();
    if (!term || term.length > 120) {
      return { errorStatus: 400, errorMessage: "Invalid search term" };
    }
    // Reject unexpected query parameters
    for (const key of url.searchParams.keys()) {
      if (key !== "term") {
        return { errorStatus: 400, errorMessage: "Unsupported query parameter" };
      }
    }
    const encoded = encodeURIComponent(term);
    return {
      upstreamUrl: `${SGDB_API_BASE}/search/autocomplete/${encoded}`,
      cacheKeyUrl: `https://gameshelf-artwork-proxy.internal/v1/search?term=${encoded.toLowerCase()}`,
    };
  }

  // 2. GET /grids/game/{id}?dimensions=600x900,342x482
  const gridsMatch = /^\/grids\/game\/(\d{1,10})$/.exec(pathname);
  if (gridsMatch) {
    const gameId = gridsMatch[1];
    const rawDims = (url.searchParams.get("dimensions") || "").trim();
    if (!rawDims) {
      return { errorStatus: 400, errorMessage: "Missing dimensions parameter" };
    }
    for (const key of url.searchParams.keys()) {
      if (key !== "dimensions") {
        return { errorStatus: 400, errorMessage: "Unsupported query parameter" };
      }
    }
    const dims = rawDims
      .split(",")
      .map((d) => d.trim())
      .filter(Boolean);
    if (dims.length === 0 || dims.some((d) => !ALLOWED_DIMENSIONS.has(d))) {
      return { errorStatus: 400, errorMessage: "Unsupported dimensions" };
    }
    const normalizedDims = Array.from(new Set(dims)).join(",");
    return {
      upstreamUrl: `${SGDB_API_BASE}/grids/game/${gameId}?dimensions=${encodeURIComponent(normalizedDims)}&types=static&nsfw=false&humor=false`,
      cacheKeyUrl: `https://gameshelf-artwork-proxy.internal/v1/grids/game/${gameId}?dimensions=${encodeURIComponent(normalizedDims)}`,
    };
  }

  // 3. GET /heroes/game/{id}
  const heroesMatch = /^\/heroes\/game\/(\d{1,10})$/.exec(pathname);
  if (heroesMatch) {
    if (Array.from(url.searchParams.keys()).length > 0) {
      return { errorStatus: 400, errorMessage: "Unsupported query parameter" };
    }
    const gameId = heroesMatch[1];
    return {
      upstreamUrl: `${SGDB_API_BASE}/heroes/game/${gameId}?types=static&nsfw=false&humor=false`,
      cacheKeyUrl: `https://gameshelf-artwork-proxy.internal/v1/heroes/game/${gameId}`,
    };
  }

  return { errorStatus: 404, errorMessage: "Not found" };
}

export default {
  async fetch(request, env, ctx) {
    if (request.method !== "GET") {
      return jsonResponse(
        { success: false, error: "Method not allowed" },
        405,
        { Allow: "GET" }
      );
    }

    const url = new URL(request.url);

    // Optional IGDB proxy route (holds IGDB_CLIENT_ID & IGDB_CLIENT_SECRET as Worker secrets)
    if (url.pathname === "/igdb") {
      const rate = await checkRateLimit(request, env);
      if (!rate.allowed) {
        return jsonResponse(
          { success: false, error: "Rate limit exceeded" },
          429,
          { "Retry-After": String(rate.retryAfterSec) }
        );
      }
      return handleIgdbRoute(url, env, ctx);
    }

    const route = resolveUpstreamUrl(url);
    if (route.errorStatus) {
      return jsonResponse({ success: false, error: route.errorMessage }, route.errorStatus);
    }

    const rate = await checkRateLimit(request, env);
    if (!rate.allowed) {
      return jsonResponse(
        { success: false, error: "Rate limit exceeded" },
        429,
        { "Retry-After": String(rate.retryAfterSec) }
      );
    }

    const apiKey = (env.SGDB_KEY || "").trim();
    if (!apiKey || apiKey === "PASTE_KEY_HERE") {
      return jsonResponse({ success: false, error: "Artwork proxy not configured" }, 503);
    }

    // Check 24-hour Cloudflare edge cache
    const cache = typeof caches !== "undefined" ? caches.default : null;
    const cacheKey = new Request(route.cacheKeyUrl, { method: "GET" });
    if (cache) {
      const cached = await cache.match(cacheKey);
      if (cached) {
        return cached;
      }
    }

    let upstreamResp;
    try {
      upstreamResp = await fetch(route.upstreamUrl, {
        method: "GET",
        headers: {
          Authorization: `Bearer ${apiKey}`,
          Accept: "application/json",
          "User-Agent": "GameShelf-ArtworkProxy/1.6",
        },
      });
    } catch {
      return jsonResponse({ success: false, error: "Upstream unavailable" }, 502);
    }

    if (upstreamResp.status === 401 || upstreamResp.status === 403) {
      return jsonResponse({ success: false, error: "Artwork service unauthorized" }, upstreamResp.status);
    }

    if (upstreamResp.status === 429) {
      const retryAfter = upstreamResp.headers.get("Retry-After") || "5";
      return jsonResponse(
        { success: false, error: "Upstream rate limited" },
        429,
        { "Retry-After": retryAfter }
      );
    }

    if (upstreamResp.status === 404) {
      return jsonResponse({ success: true, data: [] }, 200, {
        "Cache-Control": "public, max-age=3600, s-maxage=3600",
      });
    }

    if (!upstreamResp.ok) {
      return jsonResponse({ success: false, error: "Upstream error" }, 502);
    }

    const rawBody = await upstreamResp.text();

    // Ensure valid JSON before caching or returning
    try {
      JSON.parse(rawBody);
    } catch {
      return jsonResponse({ success: false, error: "Invalid upstream payload" }, 502);
    }

    const response = jsonResponse(rawBody, 200, {
      "Cache-Control": `public, max-age=${CACHE_TTL_SECONDS}, s-maxage=${CACHE_TTL_SECONDS}`,
    });

    if (cache && ctx && typeof ctx.waitUntil === "function") {
      ctx.waitUntil(cache.put(cacheKey, response.clone()));
    }

    return response;
  },
};
