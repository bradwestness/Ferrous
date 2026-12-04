using System.Security.Cryptography;
using System.Text;

namespace Ferrous.Tool.Docs;

internal static class ApiDocAssets
{
    public static string StylesHash { get; } = ComputeShortHash(StylesCss);

    public static string ScriptHash { get; } = ComputeShortHash(SearchAndThemeJs);

    private static string ComputeShortHash(string content)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }
    public const string ThemeInitScript = """
        <script>
        (function () {
          try {
            var saved = localStorage.getItem("theme");
            if (saved === "light" || saved === "dark") {
              document.documentElement.setAttribute("data-theme", saved);
            }
          } catch (e) {}
        })();
        </script>
        """;

    public const string NavToggleButton = """
        <button type="button" id="nav-toggle" class="icon-btn nav-toggle" aria-label="Toggle API outline" aria-controls="api-sidebar" aria-expanded="false" title="Toggle API outline">
          <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><line x1="3" y1="6" x2="21" y2="6"/><line x1="3" y1="12" x2="21" y2="12"/><line x1="3" y1="18" x2="21" y2="18"/></svg>
        </button>
        """;

    public const string ThemeToggleButton = """
        <button type="button" id="theme-toggle" class="icon-btn theme-toggle" aria-label="Switch color theme" title="Switch color theme">
          <svg class="icon-sun" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M4.93 4.93l1.41 1.41m11.32 11.32 1.41 1.41M2 12h2m16 0h2M4.93 19.07l1.41-1.41m11.32-11.32 1.41-1.41"/></svg>
          <svg class="icon-moon" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z"/></svg>
        </button>
        """;

    public const string StylesCss = """
        :root,
        [data-theme="dark"] {
          color-scheme: dark;
          --bg: #0d1117;
          --fg: #e6edf3;
          --muted: #8b949e;
          --card: #161b22;
          --border: #30363d;
          --accent: #f97316;
          --active-bg: rgba(249, 115, 22, 0.14);
          --backdrop: rgba(0, 0, 0, 0.55);
          --scroll-thumb: #30363d;
          --scroll-thumb-hover: #484f58;
          --tok-kw: #ff7b72;
          --tok-type: #79c0ff;
          --tok-str: #a5d6ff;
          --tok-num: #79c0ff;
          --tok-cmt: #8b949e;
          --tok-punc: #c9d1d9;
          --topbar-h: 54px;
        }
        [data-theme="light"] {
          color-scheme: light;
          --bg: #ffffff;
          --fg: #1f2328;
          --muted: #59636e;
          --card: #f6f8fa;
          --border: #d0d7de;
          --accent: #c2410c;
          --active-bg: rgba(194, 65, 12, 0.1);
          --backdrop: rgba(0, 0, 0, 0.35);
          --scroll-thumb: #c8d1da;
          --scroll-thumb-hover: #9aa4b0;
          --tok-kw: #cf222e;
          --tok-type: #0550ae;
          --tok-str: #0a3069;
          --tok-num: #0550ae;
          --tok-cmt: #6e7781;
          --tok-punc: #24292f;
        }
        @media (prefers-color-scheme: light) {
          :root:not([data-theme]) {
            color-scheme: light;
            --bg: #ffffff;
            --fg: #1f2328;
            --muted: #59636e;
            --card: #f6f8fa;
            --border: #d0d7de;
            --accent: #c2410c;
            --active-bg: rgba(194, 65, 12, 0.1);
            --backdrop: rgba(0, 0, 0, 0.35);
            --scroll-thumb: #c8d1da;
            --scroll-thumb-hover: #9aa4b0;
            --tok-kw: #cf222e;
            --tok-type: #0550ae;
            --tok-str: #0a3069;
            --tok-num: #0550ae;
            --tok-cmt: #6e7781;
            --tok-punc: #24292f;
          }
        }
        * { box-sizing: border-box; scrollbar-width: thin; scrollbar-color: var(--scroll-thumb) transparent; }
        *::-webkit-scrollbar { width: 8px; height: 8px; }
        *::-webkit-scrollbar-track { background: transparent; }
        *::-webkit-scrollbar-thumb { background: var(--scroll-thumb); border-radius: 999px; border: 2px solid transparent; background-clip: content-box; }
        *::-webkit-scrollbar-thumb:hover { background: var(--scroll-thumb-hover); background-clip: content-box; }
        body { margin: 0; font-family: system-ui, -apple-system, sans-serif; background: var(--bg); color: var(--fg); line-height: 1.5; }
        .topbar { position: sticky; top: 0; z-index: 40; min-height: var(--topbar-h); display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 0.65rem; padding: 0.55rem 1rem; border-bottom: 1px solid var(--border); background: var(--card); }
        .topbar-left, .topbar-right { display: flex; align-items: center; gap: 0.55rem; }
        .topbar-right { flex: 1 1 auto; justify-content: flex-end; min-width: 12rem; }
        .brand { display: inline-flex; align-items: center; gap: 0.45rem; color: var(--fg); text-decoration: none; font-size: 1.05rem; font-weight: 600; white-space: nowrap; }
        .brand:hover { text-decoration: none; color: var(--accent); }
        .brand-logo { width: 24px; height: 24px; border-radius: 4px; object-fit: contain; }
        #search-input { width: min(24rem, 100%); flex: 0 1 24rem; min-width: 8rem; padding: 0.4rem 0.75rem; border-radius: 6px; border: 1px solid var(--border); background: var(--bg); color: var(--fg); }
        .icon-btn { display: inline-flex; align-items: center; justify-content: center; flex: 0 0 auto; width: 2.1rem; height: 2.1rem; border-radius: 6px; border: 1px solid var(--border); background: var(--bg); color: var(--fg); cursor: pointer; }
        .icon-btn:hover, .icon-btn:focus-visible { border-color: var(--accent); color: var(--accent); outline: none; }
        .nav-toggle { display: none; }
        .theme-toggle .icon-sun { display: inline; }
        .theme-toggle .icon-moon { display: none; }
        [data-theme="light"] .theme-toggle .icon-sun { display: none; }
        [data-theme="light"] .theme-toggle .icon-moon { display: inline; }
        @media (prefers-color-scheme: light) {
          :root:not([data-theme]) .theme-toggle .icon-sun { display: none; }
          :root:not([data-theme]) .theme-toggle .icon-moon { display: inline; }
        }
        .search-results { max-width: 960px; margin: 0.75rem auto; padding: 0.75rem 1.25rem; background: var(--card); border: 1px solid var(--border); border-radius: 8px; }
        .layout { display: grid; grid-template-columns: clamp(230px, 22vw, 290px) minmax(0, 1fr); min-height: calc(100vh - var(--topbar-h)); }
        .sidebar { position: sticky; top: var(--topbar-h); height: calc(100vh - var(--topbar-h)); overflow-y: auto; border-right: 1px solid var(--border); background: var(--card); padding: 1rem 0.85rem 2rem; font-size: 0.9rem; }
        .sidebar-backdrop { display: none; }
        .sidebar-heading { font-size: 0.72rem; text-transform: uppercase; letter-spacing: 0.06em; color: var(--muted); margin: 0.25rem 0 0.5rem 0.4rem; }
        .sidebar details { margin-bottom: 0.45rem; }
        .sidebar summary { display: flex; align-items: center; gap: 0.35rem; cursor: pointer; font-weight: 600; padding: 0.25rem 0.4rem; border-radius: 5px; color: var(--fg); list-style: none; }
        .sidebar summary::-webkit-details-marker { display: none; }
        .sidebar .sidebar-chevron { color: var(--muted); flex-shrink: 0; transition: transform 0.15s ease; }
        .sidebar details[open] > summary .sidebar-chevron { transform: rotate(90deg); }
        .sidebar ul { list-style: none; margin: 0.15rem 0 0.4rem 0; padding: 0 0 0 0.65rem; }
        .sidebar li a { display: block; padding: 0.25rem 0.5rem; border-radius: 5px; color: var(--muted); text-decoration: none; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
        .sidebar li a:hover { color: var(--fg); background: var(--bg); text-decoration: none; }
        .sidebar li a.active { color: var(--accent); background: var(--active-bg); font-weight: 600; }
        .container { max-width: 960px; width: 100%; margin: 1.25rem auto; padding: 0 clamp(0.85rem, 3vw, 1.75rem) 3rem; min-width: 0; }
        .card { background: var(--card); border: 1px solid var(--border); border-radius: 8px; padding: 1rem 1.25rem; margin: 1rem 0; }
        .table-wrap { overflow-x: auto; -webkit-overflow-scrolling: touch; }
        .subtitle, .crumb { color: var(--muted); }
        h1 { font-size: clamp(1.35rem, 3vw, 2rem); word-break: break-word; }
        a { color: var(--accent); text-decoration: none; }
        a:hover { text-decoration: underline; }
        table { width: 100%; border-collapse: collapse; margin-top: 0.5rem; }
        th, td { text-align: left; padding: 0.5rem 0.65rem; border-top: 1px solid var(--border); vertical-align: top; }
        code { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 0.9em; }
        .badge { display: inline-block; font-size: 0.75rem; padding: 0.1rem 0.4rem; border-radius: 999px; border: 1px solid var(--accent); color: var(--accent); margin-left: 0.35rem; }
        .kind { font-size: 0.8rem; color: var(--muted); font-family: ui-monospace, monospace; }
        .decl-sig, .member-sig { margin: 0.5rem 0 0.85rem; padding: 0.65rem 0.85rem; border-radius: 6px; border: 1px solid var(--border); background: var(--bg); overflow-x: auto; font-size: 0.88rem; }
        .member-item { padding: 0.9rem 0; border-top: 1px solid var(--border); }
        .member-item:first-of-type { border-top: none; padding-top: 0.25rem; }
        .member-head { display: flex; flex-wrap: wrap; align-items: center; gap: 0.4rem; }
        .member-sig { flex: 1 1 auto; margin: 0; padding: 0.45rem 0.7rem; }
        .member-summary { margin: 0.55rem 0 0.4rem; }
        .doc-meta { margin: 0.35rem 0; font-size: 0.92rem; }
        .doc-block { margin: 0.55rem 0; }
        .doc-label { font-size: 0.76rem; text-transform: uppercase; letter-spacing: 0.05em; color: var(--muted); font-weight: 600; margin-bottom: 0.25rem; }
        .doc-dl { display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 0.25rem 0.85rem; margin: 0; font-size: 0.92rem; }
        .doc-dl dt { font-weight: 600; }
        .doc-dl dd { margin: 0; color: var(--fg); }
        .exc-tag { color: #f87171; }
        [data-theme="light"] .exc-tag { color: #b91c1c; }
        @media (prefers-color-scheme: light) { :root:not([data-theme]) .exc-tag { color: #b91c1c; } }
        .doc-remarks { margin: 0.6rem 0; padding: 0.55rem 0.8rem; border-left: 3px solid var(--accent); background: var(--bg); border-radius: 0 6px 6px 0; font-size: 0.92rem; }
        .doc-example pre { margin: 0.25rem 0 0; padding: 0.65rem 0.85rem; border-radius: 6px; border: 1px solid var(--border); background: var(--bg); overflow-x: auto; font-size: 0.86rem; }
        .tok-kw { color: var(--tok-kw); font-weight: 500; }
        .tok-type { color: var(--tok-type); }
        .tok-str { color: var(--tok-str); }
        .tok-num { color: var(--tok-num); }
        .tok-cmt { color: var(--tok-cmt); font-style: italic; }
        .tok-punc { color: var(--tok-punc); }
        .doc-footer { margin-top: 2.5rem; padding-top: 1rem; border-top: 1px solid var(--border); color: var(--muted); font-size: 0.82rem; display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 0.5rem; }
        .doc-footer a { color: var(--muted); text-decoration: underline; text-underline-offset: 2px; }
        .doc-footer a:hover { color: var(--accent); }
        @media (max-width: 860px) {
          .nav-toggle { display: inline-flex; }
          .layout { grid-template-columns: 1fr; }
          .sidebar { position: fixed; top: var(--topbar-h); left: 0; bottom: 0; height: auto; width: min(300px, 85vw); z-index: 35; transform: translateX(-100%); transition: transform 0.2s ease; box-shadow: 0 12px 32px rgba(0, 0, 0, 0.35); }
          body.nav-open .sidebar { transform: translateX(0); }
          .sidebar-backdrop { display: block; position: fixed; inset: var(--topbar-h) 0 0 0; z-index: 30; background: var(--backdrop); opacity: 0; pointer-events: none; transition: opacity 0.2s ease; }
          body.nav-open .sidebar-backdrop { opacity: 1; pointer-events: auto; }
        }
        @media (max-width: 520px) {
          .topbar-right { width: 100%; }
          #search-input { flex: 1 1 auto; }
          .card { padding: 0.85rem 0.95rem; }
        }
        @media (prefers-reduced-motion: reduce) {
          .sidebar, .sidebar-backdrop { transition: none; }
        }
        """;

    public const string SearchAndThemeJs = """
        (() => {
          "use strict";

          // Mobile outline drawer
          const navToggle = document.getElementById("nav-toggle");
          const backdrop = document.getElementById("sidebar-backdrop");
          const setNavOpen = (open) => {
            document.body.classList.toggle("nav-open", open);
            if (navToggle) navToggle.setAttribute("aria-expanded", String(open));
          };
          if (navToggle) {
            navToggle.addEventListener("click", () => setNavOpen(!document.body.classList.contains("nav-open")));
          }
          if (backdrop) {
            backdrop.addEventListener("click", () => setNavOpen(false));
          }
          document.addEventListener("keydown", (e) => {
            if (e.key === "Escape") setNavOpen(false);
          });

          // Theme switcher (follows system by default; clears localStorage when returning to system theme)
          const THEME_KEY = "theme";
          const root = document.documentElement;
          const darkMode = window.matchMedia("(prefers-color-scheme: dark)");
          const themeToggle = document.getElementById("theme-toggle");

          const getSystemTheme = () => (darkMode.matches ? "dark" : "light");
          const getSavedTheme = () => {
            try {
              const saved = localStorage.getItem(THEME_KEY);
              return saved === "light" || saved === "dark" ? saved : null;
            } catch {
              return null;
            }
          };
          const setSavedTheme = (value) => {
            try {
              if (value) localStorage.setItem(THEME_KEY, value);
              else localStorage.removeItem(THEME_KEY);
            } catch {}
          };
          const getEffectiveTheme = () => root.getAttribute("data-theme") || getSystemTheme();

          const syncThemeUI = () => {
            const override = root.getAttribute("data-theme");
            const effective = override || getSystemTheme();
            if (themeToggle) {
              const next = effective === "dark" ? "light" : "dark";
              let label = "Switch to " + next + " mode";
              if (override && next === getSystemTheme()) {
                label += " (follow system)";
              }
              themeToggle.setAttribute("aria-label", label);
              themeToggle.setAttribute("title", label);
              themeToggle.setAttribute("aria-pressed", String(Boolean(override)));
            }
          };

          if (themeToggle) {
            themeToggle.addEventListener("click", () => {
              const target = getEffectiveTheme() === "dark" ? "light" : "dark";
              if (target === getSystemTheme()) {
                root.removeAttribute("data-theme");
                setSavedTheme(null);
              } else {
                root.setAttribute("data-theme", target);
                setSavedTheme(target);
              }
              syncThemeUI();
            });
          }

          darkMode.addEventListener("change", () => {
            if (!getSavedTheme()) {
              root.removeAttribute("data-theme");
            }
            syncThemeUI();
          });
          syncThemeUI();

          // Symbol search
          const input = document.getElementById("search-input");
          const resultsEl = document.getElementById("search-results");
          if (!input || !resultsEl) return;

          fetch("search.json")
            .then((res) => res.json())
            .then((index) => {
              document.addEventListener("keydown", (e) => {
                if (e.key === "/" && document.activeElement !== input) {
                  e.preventDefault();
                  input.focus();
                }
              });
              input.addEventListener("input", () => {
                const q = input.value.trim().toLowerCase();
                if (!q) {
                  resultsEl.hidden = true;
                  resultsEl.innerHTML = "";
                  return;
                }
                const hits = index
                  .filter((x) => x.name.toLowerCase().includes(q) || (x.summary || "").toLowerCase().includes(q))
                  .slice(0, 20);
                resultsEl.hidden = false;
                resultsEl.innerHTML = hits.length === 0
                  ? '<p class="subtitle">No matching symbols.</p>'
                  : hits.map((h) => `<div><a href="${h.url}"><code>${h.name}</code></a> <span class="kind">${h.kind}</span></div>`).join("");
              });
            })
            .catch(() => {});
        })();
        """;
}
