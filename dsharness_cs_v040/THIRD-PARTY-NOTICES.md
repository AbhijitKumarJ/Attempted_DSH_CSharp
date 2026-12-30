# Third-Party Notices & Attribution

This repository is an independent attempt at porting concepts and selected features of **DeepSeek Harness (`dsh`)** to **C# / .NET 10 NativeAOT**. It is **not** a one-to-one parity port, it is not affiliated with or endorsed by DeepSeek or any upstream project, and we do **not** claim credit for any original architecture, protocol, or design idea from upstream projects.

## Scope of Licenses

- **This port's original C#/.NET code, additions, overlays, and examples:** Licensed under the [MIT License](LICENSE). You may use, copy, modify, merge, publish, distribute, sublicense, and/or sell them subject to the MIT copyright and permission notice.
- **Upstream ideas, protocols, and design patterns:** Governed by their respective upstream licenses below. All original copyright notices remain with their respective authors.
- **Third-party NuGet and native libraries:** Governed strictly by each library's own license listed below. Nothing in `LICENSE` alters those third-party terms.
- **Runtime user-selected external tools/services:** Optional tools invoked at runtime (for example, `node`, `rg`, `bwrap`, or user-configured LLM API endpoints) are **not** redistributed by this repository and remain governed by their own licenses/terms.

---

## Upstream Reference Projects

| Project | Version(s) Referenced | Copyright | License | Notes |
| --- | --- | --- | --- | --- |
| DeepSeek Harness (`@deepseek-ai/dsh-root`) | `0.2.2-rc.5`, `0.4.0-rc.1` | Copyright (c) 2026 DeepSeek | MIT | Primary architectural and behavioral reference for the agent loop, session event log, compaction, subagents, ACP, SDK, and headless runner. Selected packages were intentionally omitted (see [README.md](README.md)). |
| Cordis (`cordis`, `@cordisjs/plugin-loader`, `cosmokit`, `schemastery` — vendored upstream under MIT) | Via upstream `dsh` | Respective Cordis / Cosmokit contributors | MIT | Architectural reference for `Cordis.Net` and `Cordis.Net.Loader` plugin/fiber/scope semantics. |
| Agent Client Protocol (`@agentclientprotocol/sdk`) | Protocol v1 | Respective ACP contributors | Apache-2.0 | Wire protocol reference implemented independently in `Dsh.Acp.Server` (no upstream SDK code vendored). |

---

## Runtime NuGet & Native Dependencies (`Dsh.Cli` / NativeAOT)

Verified directly against package `.nuspec` metadata in the local build cache for `src/Dsh.Cli/obj/project.assets.json`.

| Package | Version | Author / Copyright | License |
| --- | --- | --- | --- |
| `Microsoft.Data.Sqlite` | `10.0.14` | Microsoft Corporation — © Microsoft Corporation. All rights reserved. | MIT |
| `Microsoft.Data.Sqlite.Core` | `10.0.14` | Microsoft Corporation — © Microsoft Corporation. All rights reserved. | MIT |
| `Microsoft.DotNet.ILCompiler` | `10.0.16` | Microsoft Corporation — © Microsoft Corporation. All rights reserved. | MIT |
| `Microsoft.NET.ILLink.Tasks` | `10.0.16` | Microsoft Corporation — © Microsoft Corporation. All rights reserved. | MIT |
| `SQLitePCLRaw.bundle_e_sqlite3` | `2.1.13` | Eric Sink — Copyright 2014–2024 SourceGear, LLC | Apache-2.0 |
| `SQLitePCLRaw.core` | `2.1.13` | Eric Sink — Copyright 2014–2024 SourceGear, LLC | Apache-2.0 |
| `SQLitePCLRaw.lib.e_sqlite3` | `2.1.13` | Eric Sink — Copyright 2014–2024 SourceGear, LLC | Apache-2.0 |
| `SQLitePCLRaw.provider.e_sqlite3` | `2.1.13` | Eric Sink — Copyright 2014–2024 SourceGear, LLC | Apache-2.0 |
| `YamlDotNet` | `16.3.0` | Antoine Aubry — Copyright (c) Antoine Aubry and contributors | MIT |
| `ZstdSharp.Port` | `0.8.5` | Oleg Stepanischev — Copyright Oleg Stepanischev 2025 | MIT |

### Native Embedded Library Note (`libe_sqlite3.so`)
The published NativeAOT output bundles `libe_sqlite3.so` via `SQLitePCLRaw.bundle_e_sqlite3` (`2.1.13`, Apache-2.0). The underlying **SQLite** C library is dedicated to the **public domain** by its authors ([sqlite.org/copyright.html](https://www.sqlite.org/copyright.html)).

---

## Test-Only NuGet Dependencies (Not Shipped in `artifacts/aot/`)

| Package | Version | Author / Copyright | License |
| --- | --- | --- | --- |
| `Microsoft.NET.Test.Sdk` | `17.13.0` | Microsoft Corporation — © Microsoft Corporation. All rights reserved. | MIT |
| `xunit` | `2.9.3` | jnewkirk, bradwilson — Copyright (C) .NET Foundation | Apache-2.0 |
| `xunit.runner.visualstudio` | `3.0.2` | jnewkirk, bradwilson — Copyright (C) .NET Foundation | Apache-2.0 |

---

## Trademarks & Disclaimers

- Product names mentioned in configuration compatibility paths, plugin identifiers, or documentation (such as DeepSeek, OpenAI, Anthropic, Cordis, SQLite) belong to their respective owners and are referenced solely for technical compatibility and attribution.
- This software is provided **"AS IS"**, without warranty of any kind. Users are responsible for reviewing security policies, sandbox settings, and provider terms before running it with elevated privileges or against external APIs.
