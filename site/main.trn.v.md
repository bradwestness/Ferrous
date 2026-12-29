# site/main

Pure-Terrane Slipform + Tarmac static site builder CLI for `ferrous.westness.cc`.
Renders `index.html`, `music-store/index.html` (highlighting `<pre class="language-*"><code>`
blocks at build time via `ext/slipform/highlight::highlight_html_blocks`), `sitemap.xml`, and
`terrane.boot.mjs` (from `ext/browser/bridge::boot_module_js`), and copies static CSS, images,
`robots.txt`, and `site/assets/oss/*` into the target output directory.

## Permissions
- Only: `alloc, io, fs`

## Dependencies
- `std` (allow: `alloc, io, fs`)
- `ext/slipform` (allow: `alloc`)
- `ext/browser` (allow: `alloc`)

## Limits
- Wasm size: <= 512 KB
- Memory: <= 16 MB
- Fuel: <= 200,000,000
- Overflow: checked

## Behavior

### `main(args: string) -> int`

Builds the static site into relative output directory `args` (defaulting to `"site-dist"` when
empty). Returns `0` on success or `1` if any required output file fails to write or copy.

- Returns `result == 0 or result == 1`
