#!/usr/bin/env python3
"""Turns compare.sh's Markdown into what docs/comparison/speed.md shows.

    scripts/bench/compare.sh ... | scripts/bench/charts.py > speed.md

Lines that are not part of a table pass through unchanged. Each table becomes
a Mermaid bar chart of the sum of its workloads per column (GitHub renders it),
followed by the table itself inside a collapsed <details>. A column with a
FAIL (or empty) cell in a summed row is left out of the chart and named under it.

Summed rows: everything but "boot", "--version" and "a later request", which
are a fixed cost or too short to compare (each time already includes the
boot).

A table whose first header cell is "MB/s" holds speeds: its chart shows the
geometric mean of the rows, where higher is better, without the "NEON alone" ones,
which do not apply to an x64 host ("-").
"""
import math
import re
import sys

SKIP = re.compile(r"boot|--version|a later request|NEON alone")
TITLES = [
    (re.compile(r"shell loop"), "Shell workloads: loop + sha256sum + gzip (s, lower is better)"),
    (re.compile(r"dotnet new web"), "ASP.NET Core: new web + build + run to the first response (s, lower is better)"),
    (re.compile(r"dotnet new console"), ".NET SDK: new console + build + run (s, lower is better)"),
    (re.compile(r"node loop"), "JavaScript (node): start + loop + JSON (s, lower is better)"),
    (re.compile(r"CPython"), "CPython: start + fib(30) (s, lower is better)"),
]


def cells(line):
    # A cell may hold an escaped pipe (`dd 32M \| sha256sum`).
    return [c.strip() for c in re.split(r"(?<!\\)\|", line.strip()[1:-1])]


def number(text):
    text = text.rstrip(" *")
    try:
        return float(text)
    except ValueError:
        return None


def chart(rows):
    unit = cells(rows[0])[0]
    head = cells(rows[0])[1:]
    body = [cells(r) for r in rows[2:]]
    summed = [r for r in body if not SKIP.search(r[0])]
    title = "Total of the table's workloads (s, lower is better)"
    for pattern, text in TITLES:
        if any(pattern.search(r[0]) for r in body):
            title = text
            break
    if unit == "MB/s":
        title = "OpenSSL: geometric mean of the hashes and AES-GCM (MB/s, higher is better)"
    names, values, missing = [], [], []
    for i, name in enumerate(head):
        vals = [number(r[i + 1]) if i + 1 < len(r) else None for r in summed]
        if not vals or any(v is None or (unit == "MB/s" and v <= 0) for v in vals):
            missing.append(name)
            continue
        names.append(name)
        if unit == "MB/s":
            values.append(round(math.exp(sum(map(math.log, vals)) / len(vals)), 1))
        else:
            values.append(round(sum(vals), 2))
    out = []
    axis = unit or "seconds"
    if names:
        top = max(values) * 1.05 or 1
        out += [
            "```mermaid",
            "xychart-beta horizontal",
            f'  title "{title}"',
            "  x-axis [" + ", ".join(f'"{n}"' for n in names) + "]",
            f'  y-axis "{axis}" 0 --> {top:.0f}' if top >= 10 else f'  y-axis "{axis}" 0 --> {top:.2f}',
            "  bar [" + ", ".join(f"{v:g}" for v in values) + "]",
            "```",
            "",
        ]
    if missing:
        out += ["Not in the chart (not measured or failed): " + ", ".join(missing) + ".", ""]
    out += [f"<details><summary>Table ({axis})</summary>", ""] + rows + ["", "</details>"]
    return out


def main():
    lines = sys.stdin.read().split("\n")
    out, table = [], []
    for line in lines + [""]:
        if line.startswith("|"):
            table.append(line)
            continue
        if table:
            out += chart(table)
            table = []
        out.append(line)
    sys.stdout.write("\n".join(out[:-1]) + "\n")


if __name__ == "__main__":
    main()
