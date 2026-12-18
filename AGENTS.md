# Contributing to NativeAOT-LLVM

This branch (`feature/NativeAOT-LLVM`) adds an LLVM code generator to
NativeAOT, for WebAssembly (browser and WASI) and other LLVM targets. Most of
the tree is the upstream .NET runtime; the LLVM work lives on top of it and is
merged with each new upstream release.

These rules apply to everyone who changes this branch, people and coding
agents alike.

## Code

### Keep the diff against upstream small

Every line changed in an upstream file has to be merged again on each upstream
update. So:

- Reuse what upstream already has (hosts, test harness, MSBuild targets,
  scripts) and adapt NativeAOT to it, rather than writing a fork-only copy.
- Put fork logic in fork-owned files: `ILCompiler.LLVM`, the LLVM-specific JIT
  files (`llvm*.cpp`, `llvm*.h`), `*.Wasm.cs` / `*.Llvm.cs` partials, and the
  NativeAOT-LLVM targets. Reach it from upstream files through the smallest
  hook you can: one guarded line or call, not a rewritten block.
- Prefer adding a condition next to existing code (`TARGET_WASM`,
  `CODEGEN_WASM`, an MSBuild `Condition`) over editing the existing code.
  Prefer implementing an interface upstream already calls over patching the
  caller.
- In upstream files, do not refactor, rename, reformat, reorder or clean up
  comments. Touch only the lines the change needs.
- When a change is no longer needed, restore the file to its exact upstream
  content so it drops out of the diff.
- Before you commit, read the diff of each upstream file and ask whether it
  could be smaller.

### Comment markers

- `// NAOT-LLVM: <why this differs>`: put this on every fork-only change
  inside a file shared with upstream. Use `<!-- NAOT-LLVM: ... -->` in
  XML/MSBuild and `# NAOT-LLVM: ...` in shell and CMake.
- `// TODO-LLVM: <what is missing>`: open work or a known gap. Use
  `TODO-LLVM-DI:` for debug info.
- Comments say what the code is for, or why, in plain sentences. They don't
  tell the history of the change or mention PRs or discussions.

### Workarounds in the wrong layer

A workaround in the wrong layer is code that solves a problem somewhere other
than where it belongs. For example, byte order fixed just before LLVM instead
of in the AOT compiler, or a test excluded in the workflow instead of fixed in
the runtime. Such code must stay findable, so it can go once upstream catches
up:

- Directly above every site, write:

  ```c
  // TODO-LLVM: <what the workaround does>; remove once <the upstream
  // capability that would replace it>. See issue #N.
  ```

  In an upstream file, keep the `NAOT-LLVM:` marker as well.
- Track it in one issue per subject, not one issue per line. Label the issue
  `upstream-workaround` and the matching `area-*` label. The issue body says:
  - what the workaround does;
  - what upstream change would make it obsolete;
  - every site, as a task list of `path:line` entries.

  When you add a new site, add it to the existing issue.
- Maintainers check the `upstream-workaround` issues on every upstream merge.

### Defines and platform families

Follow the upstream naming conventions:

- A platform family gets a `TARGET_<FAMILY>` define and its own folder, like
  `TARGET_WASM` and `Runtime/wasm`.
- A capability that can be detected gets a `HAVE_*` check in the component's
  `configure.cmake` and `config.h.in`. Cross builds answer it in a
  `tryrun.<platform>.cmake` file instead of a platform `#ifdef` in the code.
- Feature switches are positive `FEATURE_*` names. Avoid new `FEATURE_NO_*`
  names.

### Style

- Follow the style of the file you are editing: its line endings, BOM, bracing,
  naming and indentation. Don't reformat code you didn't change.
- C# follows `docs/coding-guidelines/coding-style.md`. JIT code follows
  `docs/coding-guidelines/clr-jit-coding-conventions.md`, and the rest of the
  native runtime follows `clr-code-guide.md` in the same folder.

### Tests

- The goal is the same test coverage as the upstream WASM test runs. Fix a
  failing test rather than skipping it.
- If a test really has to be excluded, give the reason next to it, for example
  `#if !CODEGEN_WASM // TODO-LLVM: <reason>`, or put an issue link in the
  exclusion list. Never disable a test silently.
- When you re-enable a test, say so in the PR.

## Commits

- The subject is `[NativeAOT-LLVM] <imperative sentence>` with no trailing
  period, for example `[NativeAOT-LLVM] Read the exit code of WASI tests on
  Unix hosts`.
- The body is a list of `- ` bullets wrapped at about 72 columns. Each bullet
  says what changed and why.
- One logical change per commit. Don't mix in unrelated formatting.
- No attribution lines for tools or AI assistants: no `Co-Authored-By` for a
  bot or model, and no "Generated with ..." lines. The same goes for PRs,
  issues, comments and branch names.
- If a commit only touches comments, docs or issue text, put `[skip ci]` in
  its subject. The full CI run is large, so save it for changes that affect
  the build or the tests.
- Rebase your branch freely until it is reviewed. After that, bring in
  `feature/NativeAOT-LLVM` with a merge, not a rebase: the reviewed commits
  stay as they are, and the conflict resolution is in one commit that is easy
  to check.

## Branches

- Name branches `naot-llvm/<topic>`, for example `naot-llvm/wasi-exit-code`.
- Use one branch and one PR per workstream. If PRs are stacked, the base PR
  merges first; then retarget the next one.

## Issues

- All work is tracked in this repository's issues. Each area issue (JIT, ILC,
  runtime, build, tests, native targets) has sub-issues under it. File a new
  issue under the area it belongs to.
- Labels:
  - one area label: `area-jit`, `area-ilcompiler`, `area-runtime`,
    `area-build` or `area-tests`;
  - `native-targets` for non-WASM LLVM targets;
  - `upstream-workaround` for workarounds in the wrong layer;
  - `blocker` or `major` for severity;
  - `tracking` for issues that only group others.
- Keep issue text about the code. Describe the gap: what happens, what
  should happen, where it happens (`path:line`), and a "Done when" that says
  when the issue can be closed.
- Don't link or mention issues or PRs in other repositories from issue text,
  because GitHub cross-posts those links. Describe the upstream behaviour in
  your own words instead.

## Pull requests

- Target `feature/NativeAOT-LLVM`. CI runs only for PRs into that branch.
- Every PR links an issue; create one first if none exists. End the body with
  one of these lines:
  - `Fixes #N` if the PR completes the issue's "Done when";
  - `Contributes to #N` if it does part of the issue, or adds a tracked
    workaround.

  If the remaining part is big, split it into a new issue.
- The PR title follows the commit subject style:
  `[NativeAOT-LLVM] <imperative sentence>`.
- Write the body as plain prose:
  - what changes, and why;
  - how it was tested, with real numbers (tests run and passed, size or time
    before and after);
  - what is not covered or is left for later.

  Don't add advertising, generated-by lines or checklists copied from a
  template.
- Keep PRs focused. A PR that touches `.github/workflows/` should change only
  what it needs there.
- PRs merge with a merge commit once CI is green.
