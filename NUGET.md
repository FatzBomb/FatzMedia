# FatzMedia as NuGet packages

A NuGet package is a zip file of compiled code that a project can add with one line. FatzMedia's packages carry
the managed code (`.dll` files for .NET) **and** the native files that belong to it (`fatzaudio.dll`,
`libfatzaudio.so`, and so on), so the two can never be out of step.

## What is published

- `FatzMedia.Audio`: the audio engine, with `fatzaudio` natives for win-x64, win-arm64, linux-x64, linux-arm64,
  osx, android and ios under `runtimes/<rid>/native`.
- `FatzMedia.Video` and the other 15 `FatzMedia.Video.*`, `FatzMedia.Motion.*`, `FatzMedia.Backdrops.*` and
  `FatzMedia.Backgrounds` packages. `FatzMedia.Video` depends on exactly the same version of `FatzMedia.Audio`, so
  adding `FatzMedia.Video` brings the matching natives with it.

They go to GitHub Packages of the FatzBomb organisation (`https://nuget.pkg.github.com/FatzBomb/index.json`), which is
free for a public repository. GitHub Packages asks for a sign-in even to read, see "Using the packages" below.

## Version numbers

One number for every package, taken from `FA_VERSION_*` in `Audio/include/fatzaudio/fatzaudio.h` (the one place it
is set), plus a suffix:

| Version | What it is |
| --- | --- |
| `1.0.0-ci.57` | Every merge to `main` that touches Audio or Video publishes one. `57` is the number of that workflow run, so a bigger number is newer. Apps pin one. |
| `1.0.0-rc.1` | A pinned release candidate, published by running the `build` workflow by hand on `main` with "prerelease" set to `rc.1`. |
| `1.0.0` | The stable release, published by running the `build` workflow by hand on `main` with "release" ticked. Bump `FA_VERSION_*` first: a stable version can only be published once. |

The Audio and Video packages of one run always share the number, and the run checks it (the "package-video" job).

## Using the packages in an app

1. One-time sign-in: create a GitHub personal access token (classic) with only `read:packages`, and store it in a
   user environment variable, for example in PowerShell:
   `[Environment]::SetEnvironmentVariable('FATZMEDIA_PACKAGES_TOKEN', '<the token>', 'User')`. Reopen Visual Studio
   and the terminal afterwards.
2. The app's `nuget.config` names the feed and reads that variable:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="fatzmedia" value="https://nuget.pkg.github.com/FatzBomb/index.json" />
  </packageSources>
  <packageSourceCredentials>
    <fatzmedia>
      <add key="Username" value="FatzBomb75" />
      <add key="ClearTextPassword" value="%FATZMEDIA_PACKAGES_TOKEN%" />
    </fatzmedia>
  </packageSourceCredentials>
  <packageSourceMapping>
    <packageSource key="fatzmedia"><package pattern="FatzMedia.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
```

3. The project references the packages with one pinned version, kept in one place (`FatzMediaVersion` in the app's
   `Directory.Build.props`): `<PackageReference Include="FatzMedia.Video" Version="$(FatzMediaVersion)" />`.
   To move to a newer FatzMedia, change that one number.

In GitHub Actions the same variable comes from a repository secret of the same name (the run's own token gets 403 on these packages): add it under the repo's Settings > Secrets and variables > Actions. The token is a classic personal access token with only `read:packages`; make it at <https://github.com/settings/tokens/new?scopes=read:packages&description=FatzMedia%20packages>.

## Cleaning up old versions

Every merge publishes a `ci` build, so they pile up. The `prune-packages` workflow removes old ones. Its weekly run is
**switched off** (these packages are public, so old versions cost nothing), and it can be run by hand. It keeps:

- the newest 10 `ci` builds of each package, and that version of every other package too, because the packages depend
  on each other at the same number,
- every version that KaMuJo or TriviaBomb pins on `main`,
- everything that is not a `ci` build (stable and `rc` versions).

One run deletes at most 400 versions, to stay within GitHub's limits; the rest go in later runs.

It reads the pins when it runs. If it cannot read one, it deletes nothing. A new app that uses these packages has to
be added to the workflow, or its pin is not protected.

**Setup, once.** The apps are private, so the workflow needs a token that can read them: a fine-grained personal
access token for the FatzBomb organisation, limited to the KaMuJo and TriviaBomb repositories, with only
"Contents: Read-only". Save it in this repository under Settings > Secrets and variables > Actions as the secret
`APP_REPOS_TOKEN`, and renew it when it expires.

A run by hand (Actions > prune-packages > Run workflow) only lists unless you untick "Only list what would be
deleted". GitHub can restore a deleted version for 30 days.

**To turn the weekly run back on,** uncomment `schedule` in the workflow. The Sunday run then only lists, until the
repository variable `PRUNE_PACKAGES` has the value `delete` (same page as the secret, Variables tab).

## Testing a FatzMedia change in an app before it is published

The apps keep a switch: build with `-p:FatzMediaFromSource=true` and the app uses the FatzMedia folder beside it
(project references, as before) instead of the packages. Build FatzMedia's native library first
(`Audio/docs/building.md`). Without the switch the app uses the published packages. Once the FatzMedia change is
merged and published, update `FatzMediaVersion` in the app.
