# site_client/main

Browser WebAssembly controller for `ferrous.westness.cc` (`Only: alloc, dom`), mounted
automatically by `terrane.boot.mjs`.

## Permissions
- Only: `alloc, dom`

## Dependencies
- `std/core` (allow: `pure`)
- `ext/browser` (allow: `alloc, dom`)

## Limits
- Wasm size: <= 64 KB
- Memory: <= 2 MB
- Fuel: <= 2,000,000
- Overflow: checked

## Behavior

### `toggle_theme_name(current: bytes) -> bytes`

Toggles `"dark"` to `"light"` and any other value to `"dark"`.

- Returns `len(result) >= 4`

| current | returns |
| --- | --- |
| "dark" | "light" |
| "light" | "dark" |
| "" | "dark" |

### `is_copy_ok(status: bytes) -> bool`

Returns `true` iff clipboard write callback status is `"ok"`.

| status | returns |
| --- | --- |
| "ok" | true |
| "err" | false |
| "" | false |

### `mount() -> unit`

Wires `#theme-toggle` (tracking system `prefers-color-scheme` and persisting explicit overrides
under `localStorage["theme"]`) and `#copy-install` (copying `#install-cmd` text to the clipboard
and toggling `.is-copied` for 1,800 ms with cancellation of any pending reset timer).

- Unchecked: `browser DOM, clipboard, matchMedia, timer, and localStorage host FFI`
