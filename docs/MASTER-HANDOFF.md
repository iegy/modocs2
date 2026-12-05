# Handoff

Next actions, in order:
1. Enable GitHub Pages (Settings → Pages → Source: GitHub Actions), then re-run the "Website" workflow or push a change under website/.
2. Run the feasibility build: Android engine per ADR 0001 on an `ubuntu-latest` runner; record time/disk.
3. Pin chosen upstream revisions + hashes in `third_party/PINS.md`.
4. Build the DOCX/XLSX/PPTX PoC on both targets; record results in docs/TEST-RESULTS.md.
5. Create the MSIX from the PoC using `packaging/store-identity.json`; validate with `tools/validate_store_identity.py`.

Secrets needed from the owner (never commit): Android release keystore (via Actions secrets). Windows Authenticode is optional.
Partner Center submission is performed by the owner.

## Reading CI results without the Actions API
Workflows publish their status and log tail to the `ci-results` branch (`results/<name>/latest.md`) via
`tools/publish_results.sh`. Read with: `git fetch origin ci-results && git show origin/ci-results:results/ci/latest.md`.
The heavy engine experiment is `.github/workflows/android-feasibility.yml` (manual: stage `configure` first, then `build`).

## Paused 2026-12-01 (owner request) — resume here
State: see docs/PROJECT-STATUS.md and docs/TEST-RESULTS.md (all results are from real CI runs; branch `ci-results`).
Verified: CI tests, Android engine *configure*, Windows MSIX packaging pipeline with the registered identity (probe app only; WACK = WARNING, untriaged).
Failed: Android engine full build x3 (missing host tools `concat-deps`/`unoidl-write`/`svidl`), root cause unknown.
Next when resuming:
1. Read the last `upstream-inspect` result (branch `ci-results`, `results/upstream-inspect/latest.md`) for the upstream Android CI recipe, then run ONE targeted diagnostic that proves the cause before any new full build.
2. Evaluate legally redistributable prebuilt engine artifacts (check licences/trademark terms) as an alternative to building from source.
3. In parallel: Windows engine feasibility inside MSIX, document tools, application UI. Android must not block Windows.
4. Triage the WACK warnings; enable/confirm GitHub Pages deployment of `website/`.
Manual workflows are triggered by pushing to branches `feasibility/*` or `inspect/*` (no Actions API needed).


## External developer handoff · Windows printing follow-up

The owner reports that Windows 10 offers only «كل الصفحات» when printing a multi-page Word document. The extension and printer model are unconfirmed. Start with DOCX in Mo Writer and include DOC if the print path differs. Compare Print and Preview → Print in Setup and Portable. Verify All, a single page, `3-7`, and `2,5-7` if supported. An invalid range should show a clear Arabic message. Independently inspect the resulting pages for the exact selection and order, then confirm on a physical Windows 10 printer when available. The owner will decide where to integrate the printing correction. [Owner report](https://github.com/iegy/modocs/issues/5#issuecomment-7442466811) · [Current relay handoff](relay/HANDOFF.md#deferred-printing-follow-up--print-01) · [Owner acceptance](relay/OWNER-ACCEPTANCE.md)
