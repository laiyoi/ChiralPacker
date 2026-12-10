"""Run wwiser's CLI without importing its GUI module.

Why this exists
---------------
`wwiser.pyz` is a Python zipapp. Its `__main__.py` does `from wwiser import wgui`
unconditionally, and `wgui` needs `tkinter`. The Windows *embeddable* Python build
(python.org's `python-*-embed-amd64.zip`, which is what this tool downloads) does **not**
ship `tkinter`, so `python.exe wwiser.pyz ...` fails with `ModuleNotFoundError: No module
named 'tkinter'` even for plain command-line use.

A zipapp is just a zip on `sys.path`, so we can add the `.pyz` to `sys.path` and import
`wwiser.wcli` directly — the GUI module is never touched.

Usage
-----
    python wwiser_cli.py <path to wwiser.pyz> [wwiser arguments...]

The working directory is whatever the caller set; wwiser resolves the `-go` output dir and
`wwnames.db3` relative to it.
"""

import sys

if len(sys.argv) < 2:
    sys.stderr.write('usage: wwiser_cli.py <path to wwiser.pyz> [wwiser arguments...]\n')
    raise SystemExit(2)

sys.path.insert(0, sys.argv[1])
sys.argv = ['wwiser'] + sys.argv[2:]

from wwiser import wcli  # noqa: E402  (must come after sys.path is patched)

wcli.Cli().start()
