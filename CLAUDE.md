# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

@AGENTS.md

## Commands

- Build (debug): `dotnet build GitLabMR/GitLabMR.csproj -c Debug`
- Windows publish: `.\build.ps1` (adds a Velopack installer with `-Pack`); macOS: `./build.sh osx-arm64` (`PACK=1` adds the Velopack `.pkg`)
- There is no test project and no linter. Verification is manual: `node --check` on the `<script>` blocks of `GitLabMR/ui.html`, then run the debug exe against an isolated `APPDATA` (see AGENTS.md).

## Architecture (needs several files to see)

- **One process, two halves.** `AppHost` (partial class split across `AppHost.cs`, `AutoRunner.cs`, `ArgoWatch.cs`, `UiPipes.cs`, `ProxyFlow.cs`, `ZaloBot.cs`, `XlsxGuard.cs`) is the single backend object. The UI is only `ui.html`, which talks to it through named messages in both directions.
- **Auto flow end to end** (Gerrit tab → ⚡ Auto): Gerrit scan loop (`AutoScanAsync`: +2 and submit, comment resolving, vetoes, Excel guard) → queue of `AutoJob` → separate GitLab loop (`RunGitLabJobsAsync`: wait for Gerrit→GitLab sync, create/merge MR via `MrWorkflow`, conflict auto-fix via Claude CLI) → `PipeWatch` (pipeline result) → `DeployWatch` (Argo pods) → Zalo through `AlertAsync` / `NotifyAsync`. Work in flight is persisted to `%APPDATA%\GitLabMR\auto\<wsId>.json` so restarts and updates resume it.
- **Single owner of Auto.** Only one app window per machine runs Auto (`auto.lock` file plus the `Local\GitLabMR.SingleInstance` mutex), because two copies would double-submit and fight over the Zalo `getUpdates` stream.
- **Pipeline panel is keyed by the GitLab workspace**, not the tab the user is on. Merges from Auto, from the MR form and from the Proxy flow all add "rounds" to the same store (`UiPipes.cs`), and Gerrit tabs show the rounds of their linked GitLab workspace.
- **Gerrit ↔ GitLab repo mapping** is name-based (`AutoRunner.MapProject`), shared by Auto, XlsxGuard and the Proxy flow. The GitLab project list comes from the cache in `WsCache`, filled by opening the GitLab tab once.
- **Updates**: Velopack on Windows and macOS (feed `releases.<channel>.json` on GitHub Releases); the `Updater` only reports a link when the app was not installed through Velopack.
- **Tokens** (GitLab, Gerrit, Zalo, Argo) are stored protected per workspace (`Platform.ProtectToken`: DPAPI on Windows, Keychain on macOS). Config lives under `Platform.AppData`; always build paths from it so isolated test instances stay isolated.
