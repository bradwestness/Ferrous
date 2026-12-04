#!/usr/bin/env python3
"""Injects real, color-coded unified git diffs between FerrousMusicStore chapter tags into index.html."""
import html
import subprocess
import sys

CHAPTER_TRANSITIONS = [
    ("chapter-02", "chapter-01-vanilla", "chapter-02-ownership-borrowing"),
    ("chapter-03", "chapter-02-ownership-borrowing", "chapter-03-structs-newtypes-builders"),
    ("chapter-04", "chapter-03-structs-newtypes-builders", "chapter-04-enums-matching"),
    ("chapter-05", "chapter-04-enums-matching", "chapter-05-collections-errors"),
    ("chapter-06", "chapter-05-collections-errors", "chapter-06-lifetimes-raii"),
    ("chapter-07", "chapter-06-lifetimes-raii", "chapter-07-zero-alloc-testing"),
    ("chapter-08", "chapter-07-zero-alloc-testing", "chapter-08-fearless-concurrency"),
    ("chapter-09", "chapter-08-fearless-concurrency", "chapter-09-async-safety"),
    ("chapter-10", "chapter-09-async-safety", "chapter-10-typestate-checkout"),
    ("chapter-11", "chapter-10-typestate-checkout", "chapter-11-web-pedantic-audit"),
    ("chapter-12", "chapter-11-web-pedantic-audit", "chapter-12-zero-alloc-primitives"),
]


def render_diff_block(repo_dir: str, prev_tag: str, curr_tag: str) -> str:
    raw = subprocess.check_output(
        [
            "git",
            "-C",
            repo_dir,
            "diff",
            "--unified=3",
            f"{prev_tag}..{curr_tag}",
            "--",
            "src/",
            "tests/",
            "Directory.Build.props",
            "Directory.Packages.props",
        ],
        text=True,
    )

    files: list[tuple[str, list[str]]] = []
    cur_file: str | None = None
    cur_lines: list[str] = []
    adds = 0
    dels = 0

    for line in raw.splitlines():
        if line.startswith("diff --git "):
            if cur_file is not None:
                files.append((cur_file, cur_lines))
            parts = line.split(" b/", 1)
            cur_file = parts[1] if len(parts) == 2 else line
            cur_lines = []
        elif line.startswith(("index ", "--- ", "+++ ", "new file mode ", "deleted file mode ")):
            continue
        else:
            if line.startswith("+") and not line.startswith("+++"):
                adds += 1
            elif line.startswith("-") and not line.startswith("---"):
                dels += 1
            cur_lines.append(line)

    if cur_file is not None:
        files.append((cur_file, cur_lines))

    compare_url = f"https://github.com/bradwestness/FerrousMusicStore/compare/{prev_tag}...{curr_tag}"
    chevron_svg = (
        '<svg class="diff-chevron" xmlns="http://www.w3.org/2000/svg" width="16" height="16" '
        'viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" '
        'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">'
        '<path d="m9 18 6-6-6-6"/></svg>'
    )
    arrow_svg = (
        '<svg xmlns="http://www.w3.org/2000/svg" width="14" height="14" '
        'viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" '
        'stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">'
        '<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/></svg>'
    )
    out = [
        '<details class="diff-details">',
        "  <summary>",
        f'    <span class="diff-summary-title">{chevron_svg}<span>Full Chapter Diff ({len(files)} file{"s" if len(files) != 1 else ""} changed)</span></span>',
        '    <span class="diff-meta">',
        f'      <span class="diff-stat-add">+{adds}</span>',
        f'      <span class="diff-stat-del">-{dels}</span>',
        f'      <a class="diff-compare-link" href="{compare_url}" onclick="event.stopPropagation()"><span>Compare on GitHub</span>{arrow_svg}</a>',
        "    </span>",
        "  </summary>",
        '  <div class="diff-body">',
    ]

    for fname, lines in files:
        out.append(f'    <div class="diff-file-hdr">{html.escape(fname)}</div>')
        out.append('    <pre class="diff-pre">')
        for ln in lines:
            esc = html.escape(ln)
            if ln.startswith("@@"):
                cls = "diff-line diff-hunk"
            elif ln.startswith("+"):
                cls = "diff-line diff-add"
            elif ln.startswith("-"):
                cls = "diff-line diff-del"
            else:
                cls = "diff-line"
            out.append(f'<span class="{cls}">{esc}</span>')
        out.append("</pre>")

    out.append("  </div>")
    out.append("</details>")
    return "\n".join(out)


def main() -> int:
    if len(sys.argv) != 3:
        print("Usage: inject-diffs.py <music-store-repo> <target-html>", file=sys.stderr)
        return 1

    repo_dir, target_html = sys.argv[1], sys.argv[2]
    with open(target_html, "r", encoding="utf-8") as f:
        content = f.read()

    for key, prev_tag, curr_tag in CHAPTER_TRANSITIONS:
        marker = f"<!-- DIFF:{key} -->"
        if marker not in content:
            print(f"Warning: marker {marker} not found in {target_html}", file=sys.stderr)
            continue
        content = content.replace(marker, render_diff_block(repo_dir, prev_tag, curr_tag))

    with open(target_html, "w", encoding="utf-8") as f:
        f.write(content)

    print(f"Injected {len(CHAPTER_TRANSITIONS)} chapter diffs into {target_html}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
