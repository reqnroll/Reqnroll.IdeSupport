# Configuration file for the Sphinx documentation builder.
#
# This is a LOCAL PREVIEW configuration only. The content under ide-support/
# is synced into reqnroll/Reqnroll's docs/ide-support/ by the Publish docs
# workflow (that repo has its own conf.py, theme, and Google Analytics wiring) — this
# file exists so contributors can build and preview the pages from this repo
# without checking out reqnroll/Reqnroll. Keep MyST settings here in sync
# with reqnroll/Reqnroll's docs/conf.py so preview rendering matches production.
#
# NOTE: the workflow copies content only. Any extension added here (such as
# 'sphinx_design', needed for the per-IDE tab sets, e.g. in
# ide-support/editing-features/syntax-highlighting.md) must also be in
# reqnroll/Reqnroll's own conf.py/requirements.txt, added there by hand, or
# that build fails with an unknown-directive error.

project = 'Reqnroll IDE Support'
copyright = '2024-2026, Reqnroll'
author = 'Reqnroll'

extensions = [
    'myst_parser',
    'sphinx_copybutton',
    'sphinx_design',
]

templates_path = ['_templates']
# OUTLINE.md and README.md are notes for maintainers, not pages of the site.
exclude_patterns = ['_build', 'Thumbs.db', '.DS_Store', 'OUTLINE.md', 'README.md']

master_doc = 'index'

# -- Options MyST -------------------------------------------------

myst_enable_extensions = [
    "attrs_block",
    "colon_fence",
    "attrs_inline",
]

myst_heading_anchors = 3

# -- Options for HTML output -------------------------------------------------

html_theme = "furo"
html_static_path = ['_static']
html_title = '%s Documentation (Preview)' % project

# Site-wide click-to-zoom lightbox for content screenshots/gifs (see
# _static/lightbox.{css,js}). Plain static assets, not a Sphinx extension,
# so nothing new needs adding to requirements.txt when this syncs into
# reqnroll/Reqnroll.
html_css_files = ['lightbox.css', 'tables.css']
html_js_files = ['lightbox.js']
