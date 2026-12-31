# RhinoAgent - Offline MCP Modeling Plugin for Rhino 8 + Grasshopper

**English** | [简体中文](README.md)

A self-contained local AI Agent plugin for **Rhino 8** (Windows 10 / Windows 11, .NET 8), focused on **industrial styling** and **structural / geometric analysis**, supporting both direct Rhino modeling control and Grasshopper parametric design.

> Current version: **v1.0.2**. Download `rhino-agent-1.0.2-rh8_30-win.yak` from GitHub Releases for offline installation, or build from source with the steps below.

## Highlights

- **Fully offline installation and operation**: all dependencies and frontend static assets are bundled locally — no external CDN requests, no telemetry. Requests are sent only to the LLM API endpoint you configure (public APIs as well as self-hosted Ollama / vLLM / OneAPI).
- **True MCP architecture (Model Context Protocol)**: built on the official C# SDK `ModelContextProtocol.Core`. A full MCP Server/Client runs inside the plugin over an in-process bidirectional pipe (`StreamServerTransport` ↔ `StreamClientTransport`); no port is opened by default. You can manually enable a **loopback-only interface** (`127.0.0.1`, MCP over HTTP / Streamable HTTP) under `Settings → Model & Runtime → Advanced Runtime Settings`, letting other local agents such as Cursor or Claude Code call the plugin's Rhino and Grasshopper tools directly. It is off by default and never exposed to external networks.
- **Industrial styling + structural/geometric analysis toolkit**: NURBS curves/surfaces, loft/sweep/revolve/boolean/fillet, volume/area/centroid/moment of inertia, Gaussian/mean curvature sampling, draft-angle checks, interference/clearance analysis, and viewport-capture visual self-check — all protected by Rhino Undo transactions.
- **Grasshopper offline parametric anti-hallucination engine**: scans `ComponentServer` locally in real time to index every available component (native and installed third-party), supports batch graph construction and wiring, slider tuning, generating Rhino 8 Python 3 / C# script components, canvas error diagnostics, and one-click Bake.
- **Windows 10 / 11 dual-compatible UI**: the main UI uses `Eto.Forms.WebView` with a 100% locally embedded frontend; if the offline Win10 environment lacks the WebView2 runtime, it automatically falls back to a pure native `Eto.Forms` UI and never prompts to download anything online.

## Quick Build & Install

```powershell
# Build and test
dotnet test

# Build a self-contained offline plugin package (including .yak)
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.2

# Overwrite update (recommended for daily development; see "Overwrite Updates" below)
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.2 -Install
```

First-time install: in Rhino 8, run `PlugInManager` and load `dist\RhinoAgent\RhinoAgent.rhp`, then run the command `RhinoAgent` to open the panel.

## Overwrite Updates (takes effect immediately)

> Background: when installing via `.yak`, Rhino ≤ 8.31 keeps old versions in `packages\8.0\rhino-agent\<version>\` and prefers loading the old one at startup. This causes "after an overwrite install the UI is still the old version; you must uninstall → restart → reinstall". It is a Yak update defect acknowledged by McNeel (old-version cleanup was fixed in 8.32 RC).

That is why this project uses a **fixed flat directory + overwrite deployment**: the plugin is installed to `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RhinoAgent\`, and every update simply overwrites that same directory — no multiple versions coexisting:

```powershell
# 1. Fully close Rhino 8
# 2. Rebuild and overwrite-deploy (the script checks for a running Rhino process and cleans legacy yak package directories)
powershell -ExecutionPolicy Bypass -File .\scripts\package-offline.ps1 -Version 1.0.2 -Install
# 3. Reopen Rhino 8 — the new version takes effect immediately
```

- Switching from `.yak` to the flat directory for the first time requires a one-time step: `PlugInManager` → uninstall the old `rhino-agent` (if still listed) → install `%APPDATA%\McNeel\Rhinoceros\8.0\Plug-ins\RhinoAgent\RhinoAgent.rhp`. After that, each update is just `-Install` overwrite + restart Rhino.
- Frontend-only changes don't even need a restart: the plugin prefers reading `ui\index.html` from disk (the embedded copy is only a fallback), so overwriting that file and reopening the panel takes effect. The right-hand panel tab shows the current version after `Rhino Agent` (e.g. `Rhino Agent v1.0.2`); hover to see the version and frontend source, so you can confirm the update took effect.
- `.yak` is still produced for distribution or offline `PackageManager` installation; for your own plugin, `-Install` is recommended.

## Extended Capabilities (v1.0.2)

- **Global / Project Skills**: `Settings → Skills` has two scopes. **Global Skills** are stored in the local config, are **always enabled**, and apply to all projects; they can only be imported from files (no manual authoring or editing), can be enabled/disabled or removed individually, and take effect when you save the config. **Project Skills** are stored in `<project>\RhinoAgent\skills\`, loaded only for that project and injected into the agent instructions; you can create/edit/import/delete them in the UI, and they take effect immediately on save. In project history, right-click a project name → "Project Skills" jumps straight to that project's Skills management.
- **Project memory**: `<project>\RhinoAgent\memory.md` is injected automatically every turn; `/记住 <note>` appends, `/记忆` views, or edit it directly under `Settings → Project & Capabilities`.
- **Automatic context**: built in and always on; each turn automatically includes the current Rhino selection. Vision-capable models also receive a 480×360 viewport thumbnail (character cap fixed internally at 2400).
- **Offline API anti-hallucination**: new `rhino_search_api_docs` indexes the local `RhinoCommon.xml` (~18k APIs); look up real signatures before writing Python/C# scripts. Grasshopper components still go through `gh_search_components`.
- **Controlled execution**: with "Approve All" enabled, every high-impact tool call requires manual approval. Even when disabled, only paths inside the project folder are allowed; out-of-bounds paths / arbitrary script and command tools always trigger a project-boundary approval first. Applies to Rhino 8 only; no external software is connected.
- **Context budget**: built in and always on; at the end of each turn the conversation shows latency, input/output tokens, and context usage (turns red above 80%; no cost shown). A thin progress bar at the bottom shows the usage ratio; when over budget, earlier turns are compressed automatically (key points preserved).
- **QA locate & report**: after curvature/geometry/interference checks, a "Locate" button (selects the problem object and zooms the viewport) and an "Export QA Report" button are generated automatically.
- **Local Agent interface**: `Settings → Model & Runtime → Advanced Runtime Settings` enables an MCP over HTTP loopback interface (off by default; listens on `127.0.0.1` only; default port `19999`; endpoint `http://127.0.0.1:19999/mcp/`). Other local agents can list and call the plugin's Rhino tools via Streamable HTTP or JSON-RPC POST.
- **Slash commands & project-level Skills**: `/帮助` (help), `/记住` (remember), `/记忆` (memory), `/质检` (QA check), plus custom skill aliases in `<project>\RhinoAgent\skills\*.md` that travel with the project.
