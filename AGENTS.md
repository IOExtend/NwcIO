# AGENTS.md

## Repository scope

NwcIO reads Navisworks NWC/NWD/NWF, writes NWC, exports structured JSON, and maps models to IOScene. Native-format reading/writing and JSON are active; the legacy compatibility exports (IFC/GLB/OBJ/HTML), coordination, schedule adapters, spatial index, selection/search sets, appearance, and XML exchange are frozen: bug fixes only. See the README's **Scope and frozen features**.

- `src/NwcIO`: native format engine and public API; native binary NWF and native TimeLiner codecs belong here. Preserve the compatibility namespaces, signatures, and assembly identity under `src/NwcIO/Compatibility`.
- `src/NwcIO.Scene`: separate IOScene adapter; use only the public NwcIO API and preserve scene identities (model key, SourceId, IfcGuid and property value forms).
- `src/NwcIO.Cli`: command-line interface and presentation; use public library APIs.
- `tests/NwcIO.Tests` and `tests/NwcIO.Scene.Tests`: xUnit tests.

## Working practices

- Read [CONTRIBUTING.md](CONTRIBUTING.md), [README.md](README.md), and any more specific instructions before editing. Keep changes focused; check existing issues and pull requests to avoid duplicate work. Preserve unrelated changes.
- Keep the core independently authored, managed .NET with no new runtime dependencies. Follow local C# style, nullable reference types, and warnings-as-errors. Do not weaken checks merely to make a build pass.
- Use synthetic fixtures, targeted regression tests, and assertions of observable behavior. Report the commands, results, skipped tests, and limitations honestly; do not claim native-application validation without running it.
- Honor the clean-room rules: no copied implementation code, decompiled/leaked source, proprietary headers, vendor SDKs or binaries. Never commit private models, customer data, private file names, paths, sizes, GUIDs or other identifying details, personal data, or credentials. Keep private fixtures outside version control.
- Submit small reviewable changes and update public docs when observable behavior changes. Release versions, tags, publishing, and merges are maintainer decisions.
- Preserve strict-reader diagnostics and avoid presenting inferred or unavailable data as authoritative format data. Keep native/scene logic distinct from command-specific output.
- Real-file tests look for private fixtures through `NWCIO_TEST_FILES` or an uncommitted `test_files` directory. Tests skip when the required fixtures are unavailable. See [fixture setup](docs/test-fixtures.md).

## Build and test

Use the SDK selected by `global.json` and the .NET 8 and 10 runtimes. From the repository root:

```sh
dotnet restore NwcIO.slnx
dotnet build NwcIO.slnx -c Release --no-restore
dotnet format NwcIO.slnx --verify-no-changes --severity error --no-restore
dotnet test NwcIO.slnx -c Release --no-build
dotnet build src/NwcIO.Scene/NwcIO.Scene.csproj -c Release -p:BuildNativeCoreOnly=true --artifacts-path ./artifacts/native-core-check
```

Run the native-only build for engine/adapter changes; keep its artifacts separate and do not package it. Both test projects target net8.0 and net10.0. Keep public tests independent of proprietary files and note which private-fixture tests were skipped. Consult CI and CONTRIBUTING.md for package/release details.
