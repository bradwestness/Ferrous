# site/main

Pure-Terrane Slipform + Tarmac static site builder CLI for `ferrous.westness.cc`.
Renders `index.html`, `music-store/index.html` (highlighting `<pre class="language-*"><code>`
blocks at build time via `ext/slipform/highlight::highlight_html_blocks`), audits internal links
and `#anchor` fragments across rendered pages via `ext/slipform/site_index::ssg_check_links`,
emits `sitemap.xml` and `terrane.boot.mjs` (from `ext/browser/bridge::boot_module_js`), copies
static CSS, images, `robots.txt`, and `site/assets/oss/*` into the target output directory, and
supports `--serve [--port <N>]` zero-Node live-reload local preview via
`ext/slipform/serve::slipform_serve`.

## Permissions
- Only: `alloc, async, clock, fs, io, net, rng`

## Dependencies
- `std` (allow: `alloc, async, clock, fs, io, net, rng`)
- `ext/slipform` (allow: `alloc, async, clock, fs, io, net, rng`)
- `ext/browser` (allow: `alloc`)

## Limits
- Wasm size: <= 768 KB
- Memory: <= 16 MB
- Fuel: <= 200,000,000
- Overflow: checked

## Behavior

### `main(args: string) -> int`

Builds the static site into relative output directory `args` (or `--out <dir>`, defaulting to
`"site-dist"` when omitted) and audits internal links and `#anchor` references. Pass `--serve`
(with optional `--port <N>`, default `8080`) to launch Slipform's live-reload preview server on
`127.0.0.1:<port>`. Returns `0` on success or `1` if link checking fails, any required output
file fails to write or copy, or preview server binding fails.

- Returns `result == 0 or result == 1`
