# OpenLethe server (single-player fork)

ASP.NET Core 9 port of the Lethe game server, reduced to what a **single local player** needs:
it runs as a child process of the PortableLethe framework, bound to `127.0.0.1`, with no
authentication, no database server and no bundled game data.

This repository is a **GitHub fork** of [`LEAGUE-OF-NINE/OpenLethe`](https://github.com/LEAGUE-OF-NINE/OpenLethe)
(`fork=true`, `parent` set, so it shows up in the upstream fork network). It was renamed from
`PortableOpenLethe` on 2026-12-08; the releases the framework polls
(`releases/latest/download/server-manifest.json`) live here.

| Upstream | Here |
| --- | --- |
| Postgres + multi-tenant accounts | one SQLite file, one fixed local account |
| Discord OAuth, JWTs, rate limits, captcha | `/auth/*` shapes kept, every one succeeds immediately |
| `Npgsql` / Fly.io / CORS / Docker | no cloud config at all; `appsettings.json` + optional env vars |
| Static data embedded in the assembly | read from `STATIC_DATA_DIR` (extracted from the game's Unity cache) |
| Mod files from Discord release channels | served from `MOD_FILES_DIR` (`BepInEx/plugins`), never downloaded |

## Run

```bat
dotnet build -c Release
dotnet publish src\OpenLethe.Server -c Release -f net9.0 --self-contained false -o _publish
_publish\OpenLethe.Server.exe
```

The framework does the equivalent, with `ASPNETCORE_URLS=http://127.0.0.1:<port>`. For a manual
run:

```bat
set ASPNETCORE_URLS=http://127.0.0.1:8080
dotnet run --project src\OpenLethe.Server -c Release
curl http://127.0.0.1:8080/health        REM -> ok
```

`run.bat` does the same from a build output.

### Nothing has to be configured

Every path is optional and defaulted under the content root:

| Key | Env override | Default | Purpose |
| --- | --- | --- | --- |
| `Port` | — | `8080` | Only used when `ASPNETCORE_URLS` is unset |
| `AllowNonLoopback` | `AllowNonLoopback` | `false` | Refuses to start on a non-loopback binding unless `true` |
| `DbPath` | `DB_PATH` | `data/openlethe.db` | SQLite file; the directory is created |
| `StaticDataDir` | `STATIC_DATA_DIR` | `static` | `<dir>/StaticData/static-data/*.json`, `<dir>/Localize/en/*.json` |
| `ModFilesDir` | `MOD_FILES_DIR` | `modfiles` | Files served as `/Lethe.dll`, `/ModularSkillScripts.dll`, `/motions.dll`, … |
| `GameDir` | `LIMBUS_GAME_DIR` | *(empty)* | Used only to locate the Unity cache for static-data extraction |
| `Plugins:Enabled` | `Plugins__Enabled` | `true` | Load `plugins/<id>/plugin.json` + assembly |
| `Plugins:Dir` | `Plugins__Dir` | `plugins` | Plugin root, relative to the content root |

`/health` answers `ok` from an in-memory route: no database, no disk, no static data. The
framework polls it every 500 ms while launching.

## Static data and mod files come from this machine

On startup `StaticDataDir` is indexed. If it holds no JSON, the server asks
`PortableLethe.UnityData.StaticDataExtractor.ExtractFromCache(gameDir, staticDir, log)` to pull
the `static_s1_0_assets_all_*` tables out of `%LOCALAPPDATA%Low\Unity\ProjectMoon_LimbusCompany`.
If that yields nothing either, the log says exactly what to do and **the server keeps running**
(see `Extraction/StaticDataBootstrap.cs`). The extractor is a compile-time reference to
`core/UnityData/PortableLethe.UnityData.csproj`; build with `-p:UseUnityData=false` to exclude
it (the server then compiles in `NullStaticDataExtractor`).

Two layouts are read, side by side:

```
<dir>/StaticData/static-data/<table>/<name>.json     an upstream checkout, hand-staged tables
<dir>/StaticData/static-data/<table>-<key>.json      what the extractor writes (flat)
```

The flat layout is grouped with the table-name list in `StaticDataTables.cs`, so a table whose
name is a prefix of another one (`ego` / `ego-gift` / `ego-gift-mirrordungeon`) never swallows its
neighbour's files; tables the list does not know yet are detected from several files sharing the
same name prefix.

`StaticData/` and `Localize/` in `src/OpenLethe.Resources` are **not** embedded or published;
they stay in the repo only as a development fixture the tests point `STATIC_DATA_DIR` at.

## No authentication

One account (`LocalUser:Id`, default `local`) is created on first start. Every `/auth/*` route
the closed-source client plugin calls keeps its shape and returns a JWT for that account
immediately; no request is ever rejected. `JwtService` only mints tokens. The account editor is
loopback-only:

| Route | Purpose |
| --- | --- |
| `GET /auth/login?session_id=…` | Parks + returns a token (JSON; HTML for `&launcher=true`) |
| `POST /auth/login`, `POST /auth/login/submit`, `POST /auth/token/submit` | Acknowledge and/or return a token |
| `POST /auth/token/poll` | Returns the token for the session (always succeeds) |
| `POST /dashboard/account` | Account + inventory as JSON: name, level, EXP, stamina, item rows with lock flags |
| `POST /dashboard/account/update` | Writes those fields (whole-list replace) |
| `POST /dashboard/actions/max-level`, `POST /dashboard/actions/unlock-all` | Bulk actions |
| `POST /dashboard/*` | Upstream save-editor JSON API, token now optional |

## DLL plugins (BepInEx-style: drop a dll)

```
plugins\                      ← shipped with the package (and created on first start)
  MyPlugin.dll                ← the mod
  MyPlugin.Helpers.dll        ← its private dependencies, next to it
  limto-schemacraft\          ← sub-directories are fine, the scan is recursive
    OpenLethe.LimtoSchemaCraft.dll
```

The loader walks `<Plugins:Dir>` **recursively**, tries every `*.dll`, and instantiates every
`OpenLethe.Plugins.IPlugin` implementation it finds (in `src/OpenLethe.PluginHost`): a collectible
`AssemblyLoadContext` with `AssemblyDependencyResolver` per assembly, `ConfigureServices` before
`builder.Build()` (so plugin services can be injected), `MapEndpoints` after. There is **no
manifest to write**; a `plugin.json` with `{"enabled": false}` in a directory still disables that
whole directory, and renaming a dll to `*.dll.disabled` skips it (it no longer matches `*.dll`).

Anything unusable — a native library, an assembly without `IPlugin`, a throwing
`ConfigureServices`, a duplicate `Id` — is written to `logs/plugins/<dll file name>.log` and
skipped; the server keeps starting. A copy of `OpenLethe.PluginHost.dll` inside the plugin tree is
rejected on purpose: the host's contract must stay the single copy in the process.

Two rules for plugin authors: reference `OpenLethe.PluginHost` with `Private=false` (and
`OpenLethe.Data`/`OpenLethe.Resources` with `Private=false` + `ExcludeAssets="runtime"`), so the
host's already-loaded instances are shared. See `docs/PLAN-图式构筑服务端插件.md` §1.2.

## Tests

```bat
dotnet test -c Release
```

SQLite means the database-backed tests always run (no Docker, no Testcontainers). They point
`STATIC_DATA_DIR` at `src/OpenLethe.Resources` so the shipped development tables are used.
