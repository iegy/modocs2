# Known issues
- No editor or installer exists yet (see PROJECT-STATUS).
- CI results cannot be read from the authoring session (GitHub API paths for Actions/Pages are blocked by its proxy).

R07.1: native client acceptance remains open after the owner's Portable freeze. Text search/copy from PDFs depends on the embedded text mapping; the synthetic Arabic subset-font fixture returned incorrect text despite rendering glyphs. Recovery cannot restore changes made after the last successful checkpoint. See docs/relay/R07.1-STABILIZATION.md for verified scope and outstanding checks.

Windows Writer, under investigation: in packaged CI runs, Unicode keystrokes injected with SendInput (VK_PACKET, 35 ms apart) right after an Arabic combining mark were sometimes lost. "مُستند" was saved as "مند": the damma and the next two letters were missing. This was seen in writer-rtf and writer-odt, about one run in four (run 47584606139). The smoke test now waits 300 ms after a combining mark. Typing with a real Arabic keyboard layout uses a different input path and is still to be checked on a physical machine (R23).
