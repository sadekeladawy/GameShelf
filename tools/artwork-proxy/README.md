# GameShelf Artwork Proxy (Cloudflare Worker)

Minimal, privacy-first Cloudflare Worker that proxies GameShelf artwork lookups to the SteamGridDB v2 API so public releases of GameShelf ship **without any embedded API key**.

## Allowed Endpoints (`GET` only)

All other methods and paths are rejected with `405` / `404` / `400`:

| Path | Forwarded Upstream Endpoint |
| --- | --- |
| `GET /search?term=<query>` | SteamGridDB `/api/v2/search/autocomplete/<query>` |
| `GET /grids/game/<id>?dimensions=600x900,342x482` | SteamGridDB `/api/v2/grids/game/<id>?dimensions=...&types=static&nsfw=false&humor=false` |
| `GET /heroes/game/<id>` | SteamGridDB `/api/v2/heroes/game/<id>?types=static&nsfw=false&humor=false` |
| `GET /igdb?title=<title>` | IGDB `/v4/games` + `/v4/game_time_to_beats` using Worker secrets `IGDB_CLIENT_ID` & `IGDB_CLIENT_SECRET` |

### Built-in protections
- **24-hour edge caching** (`Cache-Control: public, max-age=86400, s-maxage=86400`).
- **Per-IP rate limiting** (60 requests/min default, plus optional Cloudflare Rate Limiting API binding in `wrangler.toml`).
- **CORS-free JSON responses only** (no `Access-Control-Allow-*` headers).
- **Zero user logging** (IPs, search terms, and headers are never logged).

---

## Local Development (`wrangler dev`)

1. Install dependencies:
   ```powershell
   cd tools/artwork-proxy
   npm install
   ```
2. Create a local secret file `.dev.vars` (gitignored — never commit):
   ```ini
   SGDB_KEY=your_steamgriddb_api_key_here
   ```
3. Start the local Worker:
   ```powershell
   npx wrangler dev --port 8787
   ```
4. Point GameShelf at the local proxy (either via `Secrets.local.json` with `"ArtworkMode": "Proxy"` and `"ArtworkProxyUrl": "http://127.0.0.1:8787"`, or via environment variables `GAMESHELF_ARTWORK_MODE=Proxy` and `GAMESHELF_ARTWORK_PROXY_URL=http://127.0.0.1:8787`).

---

## Deploying to Cloudflare Workers

1. Sign in to Cloudflare:
   ```powershell
   cd tools/artwork-proxy
   npx wrangler login
   ```
2. Store your API keys as encrypted Worker secrets (IGDB secrets are optional; omit them to keep Steam-only game info):
   ```powershell
   npx wrangler secret put SGDB_KEY
   npx wrangler secret put IGDB_CLIENT_ID
   npx wrangler secret put IGDB_CLIENT_SECRET
   ```
3. Deploy:
   ```powershell
   npx wrangler deploy
   ```
4. Configure `Secrets.local.json` at the GameShelf repository root before building your public release:
   ```json
   {
     "ArtworkMode": "Proxy",
     "SteamGridDbKey": "",
     "ArtworkProxyUrl": "https://gameshelf-artwork-proxy.<your-subdomain>.workers.dev"
   }
   ```
   When built with `"ArtworkMode": "Proxy"`, MSBuild embeds **zero API key bytes** into `GameShelf.exe`.
