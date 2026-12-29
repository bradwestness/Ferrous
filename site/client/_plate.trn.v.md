# site_client

Pure-Terrane, Z3-verified browser WebAssembly controller (`Only: alloc, dom`) powering all
client-side interactivity across **`ferrous.westness.cc`** (`index.html` and
`music-store/index.html`): light/dark theme toggle (`#theme-toggle` with OS `prefers-color-scheme`
tracking and `localStorage` persistence under `"theme"` via `ext/browser/ux::mount_theme_toggle`),
and one-click clipboard copy with debounced `"is-copied"` state for `#copy-install` / `#install-cmd`.

Compiled to `site-dist/wasm/site.wasm` and booted via `terrane.boot.mjs` with zero hand-written
UI JavaScript.

## Permissions
- Only: `alloc, dom`

## Dependencies
- `std/core` (allow: `pure`)
- `ext/browser` (allow: `alloc, dom`)

## Entrypoint
- `main::mount`

## Limits
- Wasm size: <= 64 KB
- Memory: <= 2 MB
- Fuel: <= 2,000,000
- Overflow: checked
