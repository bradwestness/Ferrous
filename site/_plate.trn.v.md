# site

Pure-Terrane static site generator for **`ferrous.westness.cc`**, powered by Slipform
(`ext/slipform/{highlight,site_index,serve}`) and compile-time verified Tarmac templates
(`views/*.trn.{html,xml}`). Renders `index.html`, `music-store/index.html` (with build-time C#
and shell syntax highlighting plus preserved `<!-- DIFF:chapter-NN -->` placeholders for
`inject-diffs.py`), audits internal links and `#anchor` fragments via `ssg_check_links`, emits
`sitemap.xml` and `terrane.boot.mjs`, copies static site assets into `<out_dir>`, and supports
`--serve [--port <N>]` live-reload local preview via `slipform_serve`.

## Permissions
- Only: `alloc, async, clock, fs, io, net, rng, dom`

## Dependencies
- `std` (allow: `alloc, async, clock, fs, io, net, rng`)
- `ext/slipform` (allow: `alloc, async, clock, fs, io, net, rng`)
- `ext/browser` (allow: `alloc, dom`)

## Entrypoint
- `main`

## Limits
- Wasm size: <= 768 KB
- Memory: <= 16 MB
- Fuel: <= 200,000,000
- Overflow: checked
