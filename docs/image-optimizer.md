# Image optimization (WebP/AVIF) and static cache headers

Per-WebSpace delivery settings for the reverse proxy. Everything is **off by default**, so existing sites are served
exactly as before until the panel turns a feature on.

## Features

| Feature | What it does |
| --- | --- |
| Image optimization | Converts JPEG/PNG to WebP or AVIF on the fly when the browser's `Accept` header lists them, optionally resizes (`?w=`), and keeps the result in an on-disk cache. |
| Static cache headers | Adds `Cache-Control` for CSS/JS/fonts/media and images, `immutable` for hashed file names (and `/_next/static/`), optional `no-cache` for HTML. An existing `Cache-Control` from the site's app is never overwritten. Quilld only adds its default `Cache-Control` to `2xx`/`304` responses, never to error responses; a `Cache-Control` the site's own app sends on an error response is kept as it is. |

Supported proxy providers: **Caddy** and **nginx**. Traefik sites are skipped (status `supported: false`).

## How it works

- Quilld runs a small loopback listener (`system.proxy.image_optimizer.port`, default `8995`). The generated proxy config
  sends only `GET`/`HEAD` requests for `.jpg`/`.jpeg`/`.png` whose `Accept` lists `image/avif` or `image/webp` to it, and
  only for sites that enabled images.
- Static WebSpaces are read from disk. App WebSpaces (PHP, containers, ...) are fetched from the site's own backend, so
  `.htaccess`, authentication and rewrites still apply. Only `200` responses that are shared-cacheable are converted;
  `private`, `no-store`, `no-transform`, `Set-Cookie` or `Vary: Cookie` responses are passed through unchanged.
- Responses whose `Vary` names anything other than `Accept`/`Accept-Encoding` (for example `Accept-Language`) are passed
  through unchanged; when the origin sends `Accept-Encoding` in `Vary`, it is kept next to `Accept` on the converted response.
- For app sites the forwarded query string and the client's `Accept` value are part of the cache identity, because the backend receives them unchanged and may
  return a different image. A `304` from the backend that carries a new `Cache-Control` is re-checked; if it no longer
  allows shared caching, the original is fetched again and relayed untouched.
- Each proxy -> optimizer request carries a per-site token (HMAC of a node secret and the WebSpace uuid), so one site can
  never ask for another site's files.
- If the optimizer is unavailable, the request falls back to the site's own backend (app sites) or to the file on disk
  (static sites), so images are still served.

## Cache

- Keyed by source path, modification time and size (or upstream validator), output format, width and quality, so a changed
  source produces a new variant automatically.
- `?w=` is snapped to a fixed ladder (320, 480, 640, 768, 1024, 1280, 1536, 1920, 2560, 3840).
- Per-site byte quota with least-recently-used eviction, time-to-live by last use, and no writes when free disk space is
  below `min_free_disk_mb`. Publishing a variant and updating the counters happen under one per-site lock, so a variant is
  counted once even when several requests store at the same time.
- "Not worth converting" markers (`.skip`) are limited to 5000 per site; the oldest are removed first.

## Resource limits

- Only real JPEG/PNG bytes are decoded (sniffed before decoding); animated PNG is skipped.
- The pixel count is read from the image header and checked against `max_pixels` before any pixels are decoded.
- libvips runs with untrusted loaders blocked and its operation cache off.
- Each conversion has a timeout; a node-wide concurrency limit; identical concurrent requests share one job; each site has a
  conversions-per-minute limit. When a limit is hit the original image is served.
- A conversion that hits its timeout stops holding the request, but its concurrency slot (and its in-flight key) is only
  released when the worker really finishes.
- Image bodies buffered for conversion (upstream and static files) share a node-wide memory budget
  (`max_buffered_source_mb`); when it is used up, further images are streamed to the visitor untouched. A body with a known
  length is reserved for the exact array it is read into plus a small probe buffer. Without a length it is collected in one
  buffer capped at the source limit plus one chunk and copied once, so twice the source limit plus two chunks is reserved. A reservation is held until both the request and any conversion worker
  that still reads the body are done.
- A static file is read again, bounded to the size admitted by the budget; if it grew or was replaced in between, the
  original is served as-is.
- Upstream body reads that make no progress for `upstream_idle_timeout_seconds` are aborted.

## Node configuration (`config.yml`)

```yaml
system:
  proxy:
    image_optimizer:
      enabled: true
      port: 8995                   # a change takes effect after a daemon restart
      cache_directory: ""          # default: <root>/image-cache
      max_concurrency: 0           # 0 = half the CPU cores
      max_source_mb: 25
      max_pixels: 40000000
      timeout_seconds: 15
      conversions_per_minute: 120
      max_cache_mb_per_site: 4096
      min_free_disk_mb: 1024
      max_buffered_source_mb: 256
      upstream_idle_timeout_seconds: 30
```

## Per-WebSpace settings (from the panel, `performance_settings`)

```json
{
  "images": {
    "enabled": false,
    "webp": true,
    "avif": false,
    "webp_quality": 80,
    "avif_quality": 55,
    "max_width": 2560,
    "resize": true,
    "max_source_mb": 15,
    "cache_max_mb": 512,
    "cache_ttl_days": 30
  },
  "static_cache": {
    "enabled": false,
    "assets_ttl": 604800,
    "images_ttl": 2592000,
    "immutable_hashed": true,
    "html_no_cache": false
  }
}
```

Values are re-validated and clamped on the node.

## API

| Endpoint | Purpose |
| --- | --- |
| `GET /api/webspaces/{uuid}/image-cache` | Status: provider support, listener, encoder, cache size and counters (hits, conversions, bytes saved). |
| `POST /api/webspaces/{uuid}/image-cache/purge` | Body `{}` purges the whole site cache; `{"paths": ["/img/a.jpg"]}` purges listed paths (max 500). |

## HTTP/3

Caddy serves HTTP/3 automatically on HTTPS sites, no extra configuration is needed. nginx and Traefik would need
host-level listener and UDP setup outside what Quilld manages, so Quilld does not change anything for them; the status
endpoint reports `http3: "automatic"` (Caddy) or `"unsupported"`.
