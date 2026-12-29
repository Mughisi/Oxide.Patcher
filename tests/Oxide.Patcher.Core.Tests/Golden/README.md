# Golden comparison with the legacy tool

The tests in this folder patch the same project with the frozen legacy tool (`legacy/`, `OxidePatcher.exe`, run headless) and with the
new engine (verification off), and compare the outputs member by member with `IlComparer`. They run on Windows only and skip elsewhere.

- `GoldenTests`: the corpus projects (every hook kind, Modify operand kind, modifier kind and new fields; several hooks on one method) and
  the real Rust project. The intended differences from the legacy tool are the table at the top of `GoldenTests.cs`; each test asserts
  how often each one occurs. On the real Rust project the one difference is the return relocation (the new engine moves returns out of
  try blocks in every assembly; legacy only in `System.Runtime` ones; a `ret` inside a try is invalid IL, CoreCLR rejects it and Mono runs it
  but skips the enclosing finally blocks, so the relocation makes those finally blocks run, the C#-correct behaviour): the test runs the engine's own pass on the legacy outputs
  (`ReturnRelocation`), requires it to change exactly the differing methods (18), and then requires no difference at all. A second check does not use the engine's code at all: it reads the
  Cecil exception handlers and requires, for each relocated method, that the legacy body has k >= 1 `ret` inside try, catch or filter ranges,
  the new body has none, and the new instruction count is the legacy one plus (void ? 1 : k + 2).
- `IlComparerTests`: what the comparer sees (runs on every platform, no legacy tool needed).

## Environment variables

| Variable | What it does |
|---|---|
| `OXIDE_TEST_RUST_MANAGED` | The vanilla `RustDedicated_Data/Managed` folder. Read only. |
| `OXIDE_TEST_RUST_OPJ` | The real `Rust.opj` project. Read only. |
| `OXIDE_TEST_RUST_PATCHED` | The `Managed` folder the legacy tool shipped (patched), the reference output; its `Oxide.Core.dll` is used. Read only. |
| `OXIDE_TEST_LEGACY_DOCS` | A `docs.json` the legacy tool wrote for the same project and vanilla folder (see below); used by `Oxide.Patcher.Docs.DocsGeneratorRealDataTests`. |
| `OXIDE_TEST_MONO` | A Mono runtime (here the server's `MonoBleedingEdge` folder was used; see `Verification/MonoRuntime.cs`); used by `Verification/ExecutionTests` to run patched code under Mono, not by the golden tests. |
| `OXIDE_TEST_LEGACY_BUILD` | Optional: a folder holding a legacy build (`OxidePatcher.exe`) to use instead of `artifacts/legacy`. When set it must hold the tool. |

The real Rust tests skip when any of the three `OXIDE_TEST_RUST_*` variables is unset. Nothing is written to those folders: the legacy
tool patches a copy in a temporary folder, and the engine writes to memory.

## Build the legacy tool

```powershell
./tools/build-legacy.ps1 -Output artifacts/legacy
```

`artifacts/` is git-ignored. When `artifacts/legacy/OxidePatcher.exe` is missing, the tests run the script once themselves (10 minute
limit).

## Produce the legacy docs.json

The legacy tool rewrites the target folder (it creates `_Original` copies), so run it on copies:

1. Copy the vanilla `Managed` folder to a scratch folder and copy `Oxide.Core.dll` of the patched folder into it.
2. Copy `artifacts/legacy` to a scratch tool folder and put the same `Oxide.Core.dll` next to `OxidePatcher.exe`.
3. Run `OxidePatcher.exe -c <copy of Rust.opj> -p <scratch Managed> -skip -docs artifacts/legacy/rust-docs.json` (headless; `-skip`
   writes no patched assemblies). No path may contain `-skip`, `-verify` or `-unflag`: the legacy tool matches its options by substring.
4. Set `OXIDE_TEST_LEGACY_DOCS` to that file.

## Run

```powershell
$env:OXIDE_TEST_RUST_MANAGED = '<vanilla Managed folder>'
$env:OXIDE_TEST_RUST_OPJ = '<Rust.opj>'
$env:OXIDE_TEST_RUST_PATCHED = '<shipped patched Managed folder>'
$env:OXIDE_TEST_LEGACY_DOCS = "$PWD/artifacts/legacy/rust-docs.json"

dotnet build Oxide.Patcher.slnx -c Release
# The golden tests only
dotnet test --project tests/Oxide.Patcher.Core.Tests -c Release --no-build --filter-class Oxide.Patcher.Golden.GoldenTests
# The comparer's own tests
dotnet test --project tests/Oxide.Patcher.Core.Tests -c Release --no-build --filter-class Oxide.Patcher.Golden.IlComparerTests
# The docs comparison with the legacy docs.json
dotnet test --project tests/Oxide.Patcher.Core.Tests -c Release --no-build --filter-class Oxide.Patcher.Docs.DocsGeneratorRealDataTests
```

CI runs the golden tests in the Windows `golden` job of `.github/workflows/ci.yml`, without the game files: the corpus comparisons run, the
real Rust ones skip.
