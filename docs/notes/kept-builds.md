# Kept builds: one executable per main merge, for bisections without compiling

A session that stalls logs which version last ran the title without a stall (`Core.Util.GoodRuns`, the line
`good run: ... ran without a stall on version 1.0.0+<commit>` after `[watchdog] STALL` in the log and in the F8
capture). A bisection between that version and the current one only needs to boot the builds in between, if they are
kept. `build/keep-build.sh` (Linux, macOS, Git Bash on Windows) and `build/keep-build.ps1` (Windows PowerShell 5.1,
pwsh on Linux/macOS) keep them.

## Use

Run it on main after each merge (a clean checkout of the commit to keep):

```sh
build/keep-build.sh                      # this host's runtime, default store, last 20 kept
build/keep-build.sh --keep 50            # keep more
build/keep-build.sh --rid linux-arm64    # another runtime identifier
build/keep-build.sh --store /mnt/builds  # another folder (or VITASHARP_KEPT_BUILDS=/mnt/builds)
build/keep-build.sh -- -m:2              # extra dotnet publish arguments after --
```

```powershell
build/keep-build.ps1 [-Rid <rid>] [-Keep <n>] [-Store <folder>] [-Force] [-- <dotnet publish args>]
```

To keep every merge automatically, a local `post-merge` hook (`.git/hooks/post-merge`, not in the repository) can
call it when the branch is main: `[ "$(git rev-parse --abbrev-ref HEAD)" = main ] && build/keep-build.sh`.

## What it does

1. Refuses a work tree with changes to tracked files: a kept build is exactly its commit.
2. Skips a commit already kept (`--force`/`-Force` publishes it again).
3. `dotnet publish src/VitaSharp.Desktop/VitaSharp.Desktop.csproj -c Release -r <rid> --self-contained true
   -p:PublishSingleFile=true` into `<store>/<commit>.partial/`, then writes `build.txt` (`commit=`, `rid=`, `utc=`,
   `subject=`) and renames the folder to `<store>/<full commit hash>/`. A failed publish leaves nothing behind.
4. Appends `<commit> <utc> <rid>` to `<store>/kept.txt` and removes the oldest kept builds past the limit (default 20;
   a self-contained single-file desktop build is about 100-150 MB).

## The store

`--store`/`-Store`, else `VITASHARP_KEPT_BUILDS`, else `VitaSharp/kept-builds` in the local application data folder:

| System | Default store |
|---|---|
| Windows | `%LOCALAPPDATA%\VitaSharp\kept-builds` |
| Linux | `$XDG_DATA_HOME/VitaSharp/kept-builds` (`~/.local/share/...` when unset) |
| macOS | `~/Library/Application Support/VitaSharp/kept-builds` |

It is outside the repository and outside the emulator's data folder. The emulator reads the same folder
(`Core.Util.KeptBuilds`, the folder .NET names `Environment.SpecialFolder.LocalApplicationData`): when the version that
last ran a stalled title is another one and its commit is kept there (the folder named by the full hash starts with
the hash after the version's `+`, and has its `build.txt`), the good-run line ends with
`; its build is kept in <folder>`.

## Requirements

- The .NET SDK of the repository (`global.json`) and git, as for any build.
- Bash 3.2+ (`keep-build.sh`) or PowerShell 5.1+ (`keep-build.ps1`).
- Disk: the limit times the size of one build in the store's drive.

Tests: `KeepBuildScriptTests` (both scripts, with a fake `dotnet` in a scratch git repository) and `GoodRunsTests`
(the kept build in the good-run line).
