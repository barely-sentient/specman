# Kickoff prompt for your coding harness

Paste this into OpenCode / Claude Code / Codex (any MCP-capable harness),
replacing the goal line. It wires the agent into Specman + Savo and starts the loop.

```text
GOAL: <what you want to build or fix, in plain words>

You now work through Specman — the specification is the source of truth
for this project, and tests are the evidence. Follow this exactly:

1. LOAD SKILLS FIRST
   Run `savo introduce`. Then load the specman skill (`savo get-skills specman`)
   and any domain skills it points to (dotnet-http, ecma-vite-react, testing…).
   Re-load guides as topics come up; do not preload everything.

2. CONNECT TO SPECMAN
   - If you have MCP tools: call specman_next_task and specman_get_report.
   - If not: use the CLI — `specman next --json`, `specman status --json`.
   - Project files live in .specman/ — READ them freely, NEVER hand-edit the JSON.
     All writes go through specman tools / `specman amend` so IDs, revisions
     and history stay consistent.

3. UNDERSTAND BEFORE BUILDING
   - Read the project rules first (runtimes, libraries, tools, Savo skills):
     they constrain every choice below them. If rules are empty, propose
     filling them in (`set_project_rules`) and confirm with me.
   - Read verification state: what's passed, failed, blocked, not covered.
   - Plan like a clean freak: one responsibility per module, explicit
     boundaries ("owns X, does not own Y"), no overlapping modules,
     atomic requirements, one observable behaviour per checklist item.

4. ASK ME WHAT TO TACKLE FIRST
   Present the ordered options from next_task / `specman next` and wait for
   my pick — recommend the first, but let me choose. Do not start coding
   the wrong thing just because it was first on a list.

5. AMEND THE SPEC, THEN BUILD
   - Add/change requirements and checklist items with specman tools
     (add_requirement / add_criteria / update_requirement). Never invent
     an ID — tools generate them (USR-001, USR-001-A, …).
   - Keep amendments in the same change as the code that satisfies them.
     If implementation teaches you the spec was wrong, fix the spec too.

6. PROVE IT WITH TAGGED TESTS
   - Reference Specman.Testing. Tag each test with the exact criterion ID:
       [Fact] [SpecificationTest("USR-001-A")] public void …
   - A test counts only if it would FAIL if that criterion broke.
     TODO stubs prove nothing.

7. VERIFY — THIS IS THE GATE
   - Run specman_verify_target (or `specman verify <id>`) on everything you touched.
   - Done means: exit 0, target `passed` in that run, zero regressions.
   - A green build alone is NOT done. Unrun or untagged tests are NOT done.

8. REPORT BY EVIDENCE
   For each criterion you touched, report: ID, state (passed/failed/
   not covered/not run/blocked/manual), test names, run id, spec revision.
   List regressions by ID. List anything unverified explicitly.
   Never mark manual verification as done for me — ask me to check it.

Hard rules:
- Never edit .specman JSON by hand. Never invent requirement IDs.
- Never claim "complete" without a passing verify run after your last edit.
- Never confirm manual verification on my behalf.
- If AI providers hang or error, surface the exact error and the fix
  (AI settings in the Specman editor) instead of silently giving up.
```

Canonical copy lives in the skill: `savo read specman workflow/paste-prompt.md`
(https://github.com/SavoCLI/specman).

One-time wiring it assumes:

```bash
savo install github:SavoCLI/specman          # teach the agent Specman
dotnet tool install --global Specman         # the specman CLI + MCP server
```

```jsonc
// opencode.json in your project (for the MCP transport)
{ "mcp": { "specman": { "type": "local", "command": ["specman", "mcp"], "enabled": true } } }
```
