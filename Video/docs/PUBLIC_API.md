# Public API baseline

Every packable `FatzMedia.Video*` library keeps a list of its public types and members next to its
project file. `Microsoft.CodeAnalysis.PublicApiAnalyzers` (build-time only, not shipped to users)
compares the code with the list, so a public API change cannot happen by accident.

| File | Holds |
|---|---|
| `PublicAPI.Shipped.txt` | The API as of the last release (the first one: the API when the check was added). |
| `PublicAPI.Unshipped.txt` | Changes made since then. Right after a release it is only `#nullable enable`. |

## When the build fails

| Error | Meaning |
|---|---|
| RS0016 | Something public is not in either file: new, or its signature changed. |
| RS0017 | A file lists something that is gone or no longer public: removed, renamed, or its signature changed. |
| RS0026, RS0027 | A new overload with optional parameters that could break existing callers. Change the new API (usually: make the parameters required, or add them to the longest overload). |

If the change was not meant to be public, make it `internal`. If it was, record it.

## Recording an intended change

Do not edit `PublicAPI.Shipped.txt` here; changes go in the project's `PublicAPI.Unshipped.txt`.

- **Added:** let the code fix write the lines. Use the IDE's "Add to public API" fix, or from `Video\`:

  ```powershell
  dotnet format analyzers FatzMedia.Video\FatzMedia.Video.csproj --diagnostics RS0016 --severity info
  ```

  Name the project that failed. Run on the whole solution, it may update only one project's file.
- **Removed:** copy the line from `PublicAPI.Shipped.txt` into `PublicAPI.Unshipped.txt` and put
  `*REMOVED*` in front of it. If the line is still in `Unshipped` (never released), just delete it.
- **Changed signature:** both of the above.

The diff of these files then shows reviewers exactly what changed in the API.

## At a release

For each project, so that `Unshipped` is empty again:

1. For every `*REMOVED*` line, delete the matching line from `Shipped`, then the `*REMOVED*` line itself.
2. Move the remaining lines from `Unshipped` to `Shipped`.
3. Leave `#nullable enable` as the first line of both files.

## A new library

A project named `FatzMedia.Video*` with `<IsPackable>true</IsPackable>` gets the check automatically
(`Directory.Build.props`). Create both files containing only `#nullable enable`, run the command above,
and move the lines to `Shipped` if the library is part of the current release.
