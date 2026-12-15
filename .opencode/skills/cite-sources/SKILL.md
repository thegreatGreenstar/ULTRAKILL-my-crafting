---
name: cite-sources
description: "Record outside facts with exact sources and licence. Use it when you add a fact from a repository, article, video, game file or tool output. Use it also when you cite or update docs/refs.md, or when a source version changes."
---
<!-- SPDX-License-Identifier: MIT -->

# Cite sources

Every outside fact in this project names its source. A fact without a source is marked as inference or memory.

## Registry

`docs/refs.md` holds one entry per source at one exact version:

```
* **[KEY]** owner/repo, tag or commit, accessed YYYY-MM-DD. Licence: name. https://exact-url
```

- A key is short uppercase letters, digits and hyphens in square brackets, for example `[UKP]`.
- An entry names the exact commit hash or release tag for a repository, the access date for a web page, and the licence or "not stated".
- Cite a key in text as `[KEY]`. A fact from a specific file also names that file path.
- Never reuse or renumber a key. When a source moves, add a new key for the new commit and mark the old entry as superseded.
- Mark facts from inference or memory as *(unverified)*. Do not hide a guess behind a citation.

## Evidence

- Quote only the lines that decide the fact. Do not paste whole files or pages.
- Prefer a pinned commit URL over a branch name for repository files.
- Separate what the source states from what you conclude. Write "the docs do not mention X" when they do not. Do not write "X is impossible" from a missing mention.
- If two sources disagree, record both and the reason to trust one.

## Licences

- Our code is MIT. UKPassthrough is MIT and may be reused with its copyright notice. Horizon is LGPL-3.0-or-later. xspe is GPL-3.0-or-later and is a structural reference only.
- Do not copy text or code from a differently licensed project into ours unless the licence allows it and `THIRD_PARTY_NOTICES.md` records the source and terms.
- Facts and interface names are not copyrightable expression, but write them in your own words.

## When a source changes

Update the registry entry with a new key, then search the docs for the old key and re-check each claim against the new source. Leave the old entry marked superseded.
