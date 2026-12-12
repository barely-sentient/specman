# Specman

### Your spec says what must be true. Your tests prove it. Specman shows the gap — instantly.

![Specman editor: a Notion-like specification document with Passed, Failed and Not covered requirements](docs/images/editor.jpeg)

**A green build does not mean your software does what it was supposed to do.**

It means the tests you happened to write passed. The requirements you forgot to test still look finished. The spec lives in a wiki nobody trusts. Nobody can answer the simplest question in software: *"Which of our requirements are actually proven — right now, by evidence?"*

**Specman answers that question.**

Write your specification as a clean, document-style editor. Tag your existing .NET tests with the requirement they prove. Press **Run tests**. Specman executes them, matches every result back to the exact acceptance criterion, and shows you — requirement by requirement — what is **proven**, what is **failing**, what was **never tested**, and what **regressed** since the last run.

No guessing. No fake green. No 200-page spec rotting in a wiki.

```bash
dotnet tool install --global Specman
cd MyProject
specman
```

That's it. One command, and the editor is running locally.

### Prefer a single file? One `specman.exe`, nothing else to install

Specman also publishes as a **single self-contained executable** — the editor's web assets are embedded in the binary, and no .NET runtime install is required:

```bash
# from this repo (Windows x64 single exe; add -r linux-x64 / osx-arm64 for other OSes)
dotnet publish src/Specman.Cli -c Release -p:PublishProfile=single-exe -o ./single-exe
./single-exe/specman.exe        # copy this one file anywhere and run it
```

The tagged CI workflow builds it too and attaches it as the `specman-win-x64-exe` artifact. Same commands, same editor, MCP included — one file.

---

## The core idea

```text
Specification
  └── Group
        └── Requirement            USR-001  "Users can register"
              └── Acceptance criteria
                    ├── USR-001-A  "A valid registration creates an account"
                    └── USR-001-B  "The account can be retrieved"
                          └── Verification tests  ← your real .NET tests
```

Specifications define what must be built. Tests are *evidence* that it was built correctly. Specman makes that relationship explicit, traceable, and continuously verifiable.

![Specman verification report: progress, coverage, a detected regression, and run history](docs/images/report.jpeg)

## Watch it catch a regression

Break something that used to pass, and Specman doesn't just say "a test failed somewhere." It tells you which *requirement* broke:

```text
$ specman run
Run 197871d3: 2 passed, 1 failed, 3 total
  REGRESSION USR-002: passed -> failed

$ specman status
Verification progress: 33.3% passed (1/3)  Coverage (with tests): 66.7%
Passed: 1  Failed: 1  Blocked: 0  Not covered: 1  Not run: 0  Manual: 0
  failed       USR-002 (1 test)
  notCovered   USR-003 (0 tests)
REGRESSION USR-002: passed -> failed
```

`USR-002` passed in the previous run and fails now. That's a regression — flagged by name, in the editor, in the report, in the CLI, and in JSON. A test that was *already* failing doesn't get called a regression. Evidence matters.

## Never fake green

Most tools blur the difference between "implemented," "tested," and "proven." Specman doesn't. Every requirement and every acceptance criterion is always in exactly one honest state:

| State | Meaning |
|---|---|
| ● **Passed** | Associated tests exist, ran, and all passed in the latest run |
| ● **Failed** | At least one associated test failed |
| ● **Not covered** | No test has ever been associated with this |
| ● **Not run** | Tests exist, but produced no result in the latest run |
| ● **Blocked** | Verification couldn't complete — build failure, harness error, or a run that executed zero tests |
| ● **Manual** | Flagged for human verification; flips to Passed only when someone actually confirms it |

An unexecuted test is **never** a passing test. A run that executed nothing is **never** a green run. (We caught our own tool doing exactly that in testing — and fixed it. That's the standard Specman holds everything to, including itself.)

And verification progress is reported *separately* from coverage, and neither is dressed up as "implementation progress." Passed / total is what it is: the share of your spec backed by passing evidence.

## Write specs like documents, not database rows

The editor feels like writing in Notion — because specifications should be read by humans first:

- **Nested groups, requirements, and acceptance criteria** at any depth
- **Stable IDs** (`USR-001`, `USR-001-A`) that survive renames, reordering, and restructuring forever — your test tags never break because someone reworded a title
- **Inline editing** everywhere: titles, descriptions, criteria — no forms, no modals, no enterprise project-management cosplay
- **Reorder, move between groups, restructure** as the spec evolves with the product
- **Basic rich text** — bold, italic, code, bullet lists
- **Live verification status** beside every requirement: state, test count, latest results, failure messages — without leaving the document
- **Autosave** to human-readable JSON in your repo, with a revision history you can diff

```json
{
  "type": "requirement",
  "id": "USR-001",
  "title": "Users can register",
  "description": "Users must be able to register with a valid email address.",
  "acceptanceCriteria": [
    { "id": "USR-001-A", "description": "A valid registration creates a user account." },
    { "id": "USR-001-B", "description": "The newly created account can be retrieved." }
  ]
}
```

## Tag your tests. That's the whole integration.

No new test framework. No naming conventions. No restructuring your projects. One attribute:

```csharp
using Specman.Testing;

[Fact]
[SpecificationTest("USR-001-A")]
public async Task ValidRegistrationCreatesUser()
{
    // Arrange — your existing test, unchanged
    var request = new RegistrationRequest("user@example.com", "SecurePassword123!");

    // Act
    var result = await _service.Register(request);

    // Assert
    Assert.True(result.Success);
}
```

- Put it on a **method** to verify one criterion, on a **class** to verify everything inside it, list **several IDs**, or repeat the attribute
- Multiple tests can verify one requirement; one test can verify several
- Works with **xUnit, NUnit, or MSTest** — discovery reads the attribute from source, execution uses the standard `dotnet test` + TRX pipeline you already trust
- Test projects are **auto-discovered** in your repo — point Specman at an existing solution and it finds them

```xml
<!-- in your test project -->
<PackageReference Include="Specman.Testing" Version="1.2.0" />
```

## Built for coding agents, too

Specman is fully useful with no LLM in the loop — that's the point. But it's also shaped exactly the way powerful agents need:

- **Specs are JSON files in the repo.** An agent can read `.specman/` and know, precisely, what must be built — and what is still unverified.
- **Machine-readable everything:** `specman status --json`, `specman report --json`, `specman run --json`, plus a versioned HTTP API.
- **Scriptable exit codes:** `specman run` exits non-zero on failure, blockage, or an empty run — drop it into CI as-is, no server required.
- **Local-first and offline:** loopback-only server, no accounts, no cloud, no telemetry. Your spec never leaves your machine unless you commit it.

Give an agent Specman and it stops guessing what "done" means. It can see the acceptance criteria, see which ones lack evidence, write the tests, run them, and report back: *"USR-001-A and USR-001-B now pass; USR-003 still has no coverage."*

### AI help, inline — at every level

There is no AI panel to learn. Every module, group, and requirement has a small **✦ AI** button; click it and the options appear *right there*, with results underneath ready to pick from:

![Specman inline AI: checklist items suggested under a requirement, ready to add one by one](docs/images/ai-panel.jpeg)

- **Project level** — “Fill this in with AI” on the About card drafts your runtimes, libraries, tools and Savo skills; review, then Use
- **Module level** — suggest groups inside it, or write its description
- **Group level** — suggest whole requirements (with checklist items) for the group
- **Requirement level** — suggest checklist items one by one, or generate the test code ([SpecificationTest]-tagged stubs even with no AI configured)

First time only: click any **✦ AI** button — if OpenCode isn't connected yet, a **Connect OpenCode** button appears right there. Click it, approve in the browser window that opens (OAuth; credentials stay with OpenCode, Specman never sees them), come back, done. No API keys to find, copy, or configure. (If `opencode` is installed, it's even the automatic default provider.) Provider choice, models and endpoints live in one small file, `.specman/ai.json`:

Providers (set in `.specman/ai.json`, or via `SPECMAN_AI_*` environment variables):

| Provider | What it uses | Key needed |
|---|---|---|
| `ollama` | Your local Ollama server (`http://localhost:11434` by default) | none |
| `opencode-cli` | The `opencode` CLI you already signed in — including an **OpenCode Go** subscription — run headlessly | none (your existing sign-in) |
| `opencode-go` | OpenAI-compatible API at `opencode.ai/inference/go` | `OPENCODE_API_KEY` |
| `opencode-zen` | OpenAI-compatible API at `opencode.ai/inference` | `OPENCODE_API_KEY` |
| `openai` | OpenAI API | `OPENAI_API_KEY` |
| `openai-compatible` | Any custom endpoint (LM Studio, llama.cpp, …) | optional, per your server |

```jsonc
// .specman/ai.json  — keys are NEVER stored here; they come from your environment
{ "enabled": true, "provider": "ollama", "model": "llama3.1", "baseUrl": "http://localhost:11434" }
```

Environment overrides: `SPECMAN_AI_PROVIDER`, `SPECMAN_AI_MODEL`, `SPECMAN_AI_BASE_URL`, `SPECMAN_AI_API_KEY`, `SPECMAN_AI_ENABLED=false`. With a cloud provider selected, the relevant spec context is sent to that provider — choose Ollama or the OpenCode CLI if you want everything to stay on your machine.

### MCP: let coding agents drive Specman directly

Specman ships a **Model Context Protocol server** with 18 tools, two transports, and prompt templates:

```bash
specman mcp        # stdio transport — for OpenCode and any local MCP client
# or, while the editor runs:  POST /api/v1/mcp
```

OpenCode (`opencode.json` in your project):

```jsonc
{
  "mcp": {
    "specman": { "type": "local", "command": ["specman", "mcp"], "enabled": true }
  }
}
```

Tools include `list_specifications`, `get_specification`, `create_specification`, `set_project_rules`, `add_group`, `add_requirement`, `add_criterion`, **`add_criteria`** (bulk bullet points), `update_requirement`, `get_report`, `list_uncovered` ("what should I work on next?"), `get_requirement_status`, `run_tests`, `get_run`/`list_runs`, `generate_test_stubs`, plus AI-backed `ai_suggest_criteria`, `ai_draft_requirement`, and `ai_explain_failures`. Resources at `specman://specifications`, `specman://report`, `specman://runs`, and prompts like `draft_acceptance_criteria` and `write_tests_for_requirement` round it out. Typical agent loop: *"check what's uncovered, draft criteria for it, stub the tests, run them, tell me what's still red."*

### Teach your agent with the Specman Savo skill

Agents shouldn't guess this API — install the [`specman` skill](https://github.com/SavoCLI/specman) so OpenCode (or any Savo-aware agent) learns the amendment rules, verification states, and the full loop:

```bash
savo install github:SavoCLI/specman        # per-project
savo install github:SavoCLI/specman -g     # everywhere
```

Then open your project in OpenCode, wire the MCP server as above, and say *"use specman"*. The agent reads the report and uncovered list, amends the spec through tools (IDs, revisions, and history handled for it), implements against the criteria, tags tests with `[SpecificationTest]`, runs verification, and reports by criterion ID — only what the evidence proves.

## Everything lives in your repo

```text
MyProject/
├── .specman/
│   ├── project.json                  # workspace manifest
│   ├── specifications/
│   │   └── user-management.json      # each spec: one readable, diffable JSON file
│   ├── results/
│   │   └── run-20261212….json        # every execution, pinned to the spec revisions it ran against
│   └── history/
│       └── user-management/          # snapshot before every save
├── src/  tests/  …
```

APIs, the editor, the CLI, and future integrations all consume the same model. There's one source of truth, and Git can see all of it.

## Specman vs. the alternatives

| | Wiki / doc + spreadsheet | Line-coverage report | Ticket board | **Specman** |
|---|---|---|---|---|
| Knows which *requirement* each test proves | ✗ | ✗ | ✗ | ✓ |
| Tells you what's untested, by requirement | ~ manual | ✗ (lines ≠ requirements) | ~ manual status | ✓ automatic |
| Detects regressions against previous runs, by name | ✗ | ✗ | ✗ | ✓ |
| Spec lives in the repo, diffable in Git | ✗ | — | ✗ | ✓ |
| One command, zero restructuring | — | — | — | ✓ |
| Honest about unrun / blocked / manual | ✗ | ✗ | ✗ | ✓ never fake green |

## CLI

```bash
specman              # start the editor (initialises .specman/ if needed)
specman mcp          # start the MCP server on stdio (for OpenCode / MCP clients)
specman init         # initialise a workspace here
specman run          # discover + execute test projects, record results, flag regressions
specman status       # verification summary at a glance
specman report       # full report            (--json for machine-readable output)
specman serve --port 5199 --no-open
```

## Under the hood

| Project | What it does |
|---|---|
| `src/Specman.Core` | Specification model, persistence, validation, Roslyn association discovery, `dotnet test` execution + TRX parsing, verification & regression math, reporting, AI providers (Ollama / OpenAI-compatible / OpenCode CLI) + test-stub generation — zero UI/HTTP dependencies |
| `src/Specman.Testing` | The `[SpecificationTest]` attribute your test projects reference (published as its own NuGet package) |
| `src/Specman.Cli` | The `specman` tool: CLI + thin ASP.NET Core minimal-API layer (ProblemDetails errors), the inline AI endpoints, and the MCP server (stdio `specman mcp` + `POST /api/v1/mcp`) |
| `frontend` | React + TypeScript editor, strict TS, Sass design tokens — built with **esbuild + esbuild-sass-plugin (deliberately no Vite)** into hashed assets served by the tool |
| `tests/Specman.Tests` | 48-test suite covering persistence, stable IDs, discovery, verification/regression rules, AI providers, MCP protocol + stdio transport, and real-HTTP integration — all in temp directories, never touching your data |

Requires the **.NET 10 runtime** (Node ≥ 18 only if you rebuild the frontend from source).

```bash
dotnet test Specman.slnx                                    # backend tests
npm --prefix frontend install && npm --prefix frontend run build   # frontend (typecheck: `run typecheck`)
dotnet pack src/Specman.Cli -c Release -p:BuildFrontend=true -o ./pkg
```

## Publishing to NuGet (maintainers)

`.github/workflows/publish-nuget.yml` builds the frontend, runs the full test suite, and packs **both** packages — the `Specman` .NET tool and the `Specman.Testing` library (versions always move together):

- **Push a `v*` tag** (e.g. `v1.2.0`) → version comes from the tag, publish runs automatically.
- **Manual dry run:** Actions → *Publish to NuGet* → Run workflow (packs + uploads artifacts; tick *publish* only when you mean it).

Publishing uses [**NuGet Trusted Publishing**](https://learn.microsoft.com/nuget/create-packages/publish-a-package#trusted-publishing) — GitHub Actions exchanges a short-lived OIDC token for a scoped, temporary API key. **No long-lived API key is stored anywhere.** One-time setup:

1. On nuget.org, go to your profile → **Trusted Publishing** → add a policy with exactly:
   - **Username:** your nuget.org username (the packages' owner)
   - **Repository Owner:** `barely-sentient`
   - **Repository Name:** `specman`
   - **Workflow Name:** `publish-nuget.yml` (the workflow *file name* only — it must match exactly)
   - **Environment Name:** *(leave blank — the workflow doesn't use a GitHub Environment)*
2. In this repo: Settings → Secrets and variables → Actions → add **`NUGET_USER`** = your nuget.org username.

That's it. The workflow requests `id-token: write`, runs `NuGet/login-action` with `NUGET_USER`, and pushes both packages with the temporary key it gets back. Until the profile + secret exist, tagged runs will build/test/pack/upload artifacts successfully and then fail at the login step — nothing broken, just unpublished. (First publish also reserves the package IDs `Specman` and `Specman.Testing` under your account.)

## Honest limitations

v1, today: reordering is via buttons/menus (no drag-and-drop yet); associations come from source attributes (runtime-generated tests without them won't associate); test projects run sequentially; manual verification is a single local confirmation. No plugin system, no cloud sync, no ten-agent roadmap — a sharp local tool that does one job completely.

## The principle

> **Specifications define what must be built; tests provide evidence that it has been built correctly; Specman makes that relationship visible and continuously verifiable.**

Stop trusting green checkmarks that can't tell you *what* they proved.

```bash
dotnet tool install --global Specman
cd MyProject && specman
```

## License

MIT — see [LICENSE](LICENSE). Use it, fork it, ship it.

---

*Built with the [Savo](https://github.com/SavoCLI/cli) skills `dotnet-http` and `ecma-vite-react` — specialist guidance loaded on demand through the Savo lifecycle, applied where it fits, adapted where the brief demanded otherwise (esbuild, not Vite).*
