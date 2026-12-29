# site

Pure-Terrane static site generator for **`ferrous.westness.cc`**, powered by Slipform
(`ext/slipform/highlight`) and compile-time verified Tarmac templates (`views/*.trn.{html,xml}`).
Renders `index.html`, `music-store/index.html` (with build-time C# and shell syntax highlighting
plus preserved `<!-- DIFF:chapter-NN -->` placeholders for `inject-diffs.py`), `sitemap.xml`, and
`terrane.boot.mjs`, and copies static site assets into `<out_dir>`.

## Permissions
- Only: `alloc, io, fs, dom`

## Dependencies
- `std` (allow: `alloc, io, fs`)
- `ext/slipform` (allow: `alloc`)
- `ext/browser` (allow: `alloc, dom`)

## Entrypoint
- `main`

## Limits
- Wasm size: <= 512 KB
- Memory: <= 16 MB
- Fuel: <= 200,000,000
- Overflow: checked
