# Milestone 6 Implementation Plan: Reflection-Free NativeAOT (`Ideation/10.md`)

**Goal:** Make the entire `.NET 10` solution NativeAOT-compatible with zero trim/AOT warnings, hard-disable `System.Text.Json` reflection fallback in `Dsh.Cli` and `Dsh.AotVerification.Tests`, verify all 226+ unit/integration tests pass cleanly, and publish + smoke-test a standalone NativeAOT `dsh` binary.

**Architecture:** 3 sequential tasks on `feat/native-aot` using `superpowers:subagent-driven-development`.

**Design Spec:** `docs/superpowers/specs/2026-12-07-milestone-6-native-aot-design.md`

---

## Global Constraints
- Target `net10.0`, C# 14, `Nullable=enable`, `ImplicitUsings=enable`, `TreatWarningsAsErrors=true`.
- **Zero new external runtime NuGet dependencies** in `src/` (NativeAOT uses cached `Microsoft.DotNet.ILCompiler 10.0.12` when publishing `Dsh.Cli`).
- Preserve all existing behavioral contracts (ADR-001 through ADR-021), including `JsonElement` Undefined checks, polymorphic discriminator serialization (`SurfaceOp`, `ContentBlock`, `Message`, `StreamChunk`, `FinishReason`), `SessionPersistenceCorruptionException` mapping on `"null"` headers/events, `JsonRpcLineTransport.OnResponseSent` ordering, and `dsh` stdout/stderr separation.

---

## Task 1: Composable `LosslessJson`, Assembly `JsonSerializerContext`s & Reflection Removal (`src/`)

**Scope:**
1. **`src/Dsh.Llm.Core/LlmJsonContext.cs` & `src/Dsh.Core.Session/SessionJsonContext.cs` & `LosslessJson.cs`:**
   - Replace `LosslessJson.cs` with `EmptyJsonObject` + thread-safe composable `_resolvers` chain (`[LlmJsonContext.Default, SessionJsonContext.Default]` + `RegisterResolver(...)` + `MakeReadOnly(populateMissingResolver: false)`), keeping `JsonValueKind.Undefined` guard and `ResolveSerializationType` for polymorphic runtime instances, plus AOT-safe helpers (`Snapshot<T>`, `Deserialize<T>(JsonElement / ReadOnlySpan<byte> / string)`, `SerializeToUtf8Bytes<T>`, `Serialize<T>(Stream, T)`, `SerializeToElement<T>`, `GetRequiredTypeInfo<T>()`).
   - Ensure `LlmJsonContext` covers all `Message`, `ContentBlock`, `StreamChunk`, `FinishReason`, `AssistantStreamRecord`, `TokenUsage`, `ToolSchema`, `CallConfig`, `ReplayEnvelope`, `TimedStreamChunk`, `LlmFailure`, concrete leaf subtypes, `JsonElement`, `JsonObject`, and primitive/collection types (`string`, `int`, `bool`, `double`, `object`, `IReadOnlyList<string>`).
   - Ensure `SessionJsonContext` covers `EmptyJsonObject`, `SessionHeader`, `SurfaceOp`, `AppendSurfaceOp`, `ReplaceSurfaceOp`, `SessionEvent`, `List<SessionEvent>`, `IReadOnlyList<SessionEvent>`, `TurnEndReason`, `TurnStartData`, `TurnEndData`, `StepStartData`, `StepEndData`, `EndSeedData`, `*EventData`, `Dictionary<string, string>`, `IReadOnlyDictionary<string, string>`.
2. **Upper Assembly `JsonSerializerContext`s + `[ModuleInitializer]` Registration:**
   - `src/Dsh.Core.Agent/AgentJsonContext.cs` (`ModelSelection`)
   - `src/Dsh.Core.AgentLoop/AgentLoopJsonContext.cs` (`AssistantAttemptData`, `AssistantMessageWithStreamData`, `InboxSpliceData`)
   - `src/Dsh.Session.Persistence.Jsonl/JsonlPersistenceJsonContext.cs` (`JsonlHeaderLine`, `SessionEvent` — make `JsonlHeaderLine` `public` cleanly so no `CS0053`) + update `JsonlFrameCodec.cs` to use `LosslessJson` / `JsonlPersistenceJsonContext` cleanly without losing corruption error semantics.
   - `src/Dsh.Session.Projection/ProjectionJsonContext.cs` (`TurnBoundaryState`, `ProjectionSnapshot`, `ProjectionCheckpointRow`, `ProjectionCheckpoint`) + update `ProjectionTypes.cs:43` to `LosslessJson.Deserialize<TState>(element)`.
   - `src/Dsh.Compaction.Basic/CompactionJsonContext.cs` (`ShadowedRange`, `CompactionStartData`, `CompactionSummaryData`, `CompactionEndData`, `CompactionPruneData`, `ContextPressureState`, `ContextPressureView`, `IReadOnlyList<int>`).
   - `src/Dsh.Sdk.Protocol/ProtocolTypes.cs` & `SdkProtocolJsonContext.cs` (`Params`/`Result` changed to `JsonElement?`, `public` `JsonRpcRequestFrame`/`JsonRpcNotificationFrame`/`JsonRpcResponseFrame`/`JsonRpcErrorObject`, `public sealed partial class SdkProtocolJsonContext`, all protocol DTOs) + update `JsonRpcLineTransport.cs` (`EmptyJsonObject.Instance`, `LosslessJson.Snapshot`, generic `WriteFrameAsync<T>(..., JsonTypeInfo<T>, ...)` preserving `ExecuteWithWriteGateAsync`, `FlushWriterCoreAsync`, and `_responseSentHandler`).
   - `src/Dsh.Session.WorkingDirectory/WorkingDirectoryJsonContext.cs` (`WorkingDirectoryChangedData`, `GetWorkingDirectoryArgs`, `GetWorkingDirectoryOutput`, `ChangeWorkingDirectoryArgs`, `ChangeWorkingDirectoryOutput`).
   - `src/Dsh.Tool.ShellPersistent/PersistentShellJsonContext.cs` (`ShellCommandArgs`, `ShellExecutionResult`).
   - `src/Dsh.Tool.ReadImage/ReadImageJsonContext.cs` (`ReadImageArgs`, `ReadImageOutput`).
   - `src/Dsh.Cli/CliJsonContext.cs` (`WriteIndented = true`, `ProfileManifest`) + update `ProfileStore.cs`.
3. **Remove Reflection from `Dsh.Core.Tools`, `Cordis.Net.Loader`, `Dsh.Core.AgentLoop`, `Dsh.Sdk.Server`, `Dsh.Sdk.Client`, and wire `IExpressionServiceReader` on `SdkAppStartupInfo`:**
   - `src/Dsh.Core.Tools/ToolContracts.cs`: remove `new DefaultJsonTypeInfoResolver()`, use `LosslessJson.Options.GetJsonSchemaAsNode(type, ExporterOptions)` with `[Description]` `TransformSchemaNode`, `LosslessJson.Deserialize<TArgs>`, `LosslessJson.Snapshot`.
   - `src/Cordis.Net.Loader/ExpressionEvaluator.cs`: remove `GetType().GetProperty(...)` fallback; require `IExpressionServiceReader` / `IReadOnlyDictionary<string, object?>`.
   - `src/Dsh.Sdk.App/Dsh.Sdk.App.csproj` & `SdkAppStartupPlugin.cs`: add reference to `Cordis.Net.Loader` and implement `IExpressionServiceReader` on `SdkAppStartupInfo`.
   - `src/Cordis.Net.Loader/PluginCatalog.cs`: extract dynamic `.dll` loading out behind `Func<string, IPlugin?>? dynamicResolver = null` (zero `AssemblyLoadContext`/`Activator` in `Cordis.Net.Loader`).
   - Replace reflection `JsonSerializer` / `new { }` calls in `ReactLoopAgent.cs:658`, `HarnessSdkJsonRpcServer.cs`, `SdkUserQuestionBridge.cs`, `HarnessClient.cs`, and `DeepSeekHarness.cs` with `EmptyJsonObject.Instance` and `LosslessJson` typed helpers.

4. **Align Existing Test Assemblies (`tests/`):**
   - Add per-assembly `[ModuleInitializer]` `JsonSerializerContext`s for test-local DTOs (`AddArgs`, `GreetArgs`, `GreetOutput`, `SlowReadArgs`, `DelayArgs`, `OffloadImageData`, `CounterState`, etc.) and replace reflection `new { }` / `.Deserialize(LosslessJson.Options)` / `JsonSerializer.Serialize(anon)` across all existing tests with `EmptyJsonObject.Instance`, `JsonObject`, `JsonDocument`, or `LosslessJson` typed helpers.

**Acceptance Criteria:**
- Existing tests across all 8 test suites pass `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` (226/226 green, 0 warnings) with `LosslessJson` locked at `MakeReadOnly(populateMissingResolver: false)` and zero reflection in `Dsh.Core.Tools`, `Cordis.Net.Loader`, and `Dsh.Sdk.Protocol`.

---

## Task 2: Enable Global AOT/Trim Analyzers, `Dsh.Cli` `PublishAot`, & Verify NativeAOT Publish

**Scope:**
1. **`Directory.Build.props`:**
   - Enable `<IsAotCompatible>true</IsAotCompatible>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` globally alongside `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`.
2. **`src/Dsh.Cli/Dsh.Cli.csproj` & `Program.cs`:**
   - Add `<PublishAot>true</PublishAot>`, `<OptimizationPreference>Speed</OptimizationPreference>`, `<StripSymbols>true</StripSymbols>`, `<StackTraceSupport>false</StackTraceSupport>`, `<InvariantGlobalization>true</InvariantGlobalization>`, and `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`.
   - Add explicit `LosslessJson.RegisterResolver(...)` calls at the top of `Program.cs` across ALL contexts (`AgentJsonContext`, `AgentLoopJsonContext`, `JsonlPersistenceJsonContext`, `ProjectionJsonContext`, `CompactionJsonContext`, `SdkProtocolJsonContext`, `WorkingDirectoryJsonContext`, `PersistentShellJsonContext`, `ReadImageJsonContext`, `CliJsonContext`).
3. **Offline ILCompiler Restore & Warning Elimination:**
   - Run `dotnet restore Dsh.slnx --source /home/abhijit/.nuget/packages` (offline cache, zero network).
   - Fix any `IL2026` / `IL2075` / `IL3050` / trim/AOT warnings surfaced anywhere in `src/` or `tests/` cleanly (no blanket warning suppressions; replace any remaining reflection calls with static `JsonTypeInfo<T>`, `JsonObject`, or typed wrappers).
4. **NativeAOT Binary Build Verification:**
   - Run `dotnet publish src/Dsh.Cli/Dsh.Cli.csproj -c Release -r linux-x64 --no-restore -o ./artifacts/aot` (or restore `-r linux-x64 --source /home/abhijit/.nuget/packages` offline) and verify zero warnings/errors and executable `./artifacts/aot/dsh`.

**Acceptance Criteria:**
- `dotnet build Dsh.slnx --no-restore -p:TreatWarningsAsErrors=true` succeeds with `0` warnings and `0` errors across all 28 projects.
- `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s` passes `226/226` cleanly.
- `./artifacts/aot/dsh --version` and `./artifacts/aot/dsh sdk-minimal --dump-default-config` execute cleanly in standalone NativeAOT mode.

---

## Task 3: `tests/Dsh.AotVerification.Tests`, E2E NativeAOT Subprocess Verification & ADR Completion

**Scope:**
1. **`tests/Dsh.AotVerification.Tests/` & `Dsh.slnx`:**
   - Create `tests/Dsh.AotVerification.Tests/Dsh.AotVerification.Tests.csproj` with `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>`, matching `xunit` package versions, referencing `Dsh.Cli` and `Dsh.Sdk.Client`, and add it under `/tests/` in `Dsh.slnx`.
   - Write `AotSerializationTests.cs` (strict TDD) covering:
     - `JsonSerializer.IsReflectionEnabledByDefault == false` assertion.
     - Schema export + `[Description]` retention for `get_working_directory`, `change_working_directory`, `bash`, `pwsh`, and `read_image` without `DefaultJsonTypeInfoResolver`.
     - Lossless round-trip serialization for `LlmJsonContext`, `SessionJsonContext` (including polymorphic `SurfaceOp` / `ContentBlock`), `AgentJsonContext`, `AgentLoopJsonContext`, `JsonlPersistenceJsonContext`, `ProjectionJsonContext` (`TurnBoundaryState`), `CompactionJsonContext` (`CompactionSummaryData`, `ContextPressureState`), `SdkProtocolJsonContext` (`SessionEventNotification`, `JsonRpcRequestFrame`), `WorkingDirectoryJsonContext`, `PersistentShellJsonContext`, `ReadImageJsonContext`, and `CliJsonContext` (`ProfileManifest`).
     - `ExpressionEvaluator` `!ctx sdkAppStartup.exitedEarly` evaluation without `Type.GetProperty` reflection (and verifying non-`IExpressionServiceReader` objects throw `NotSupportedException`).
     - Unregistered arbitrary POCO fails closed under `LosslessJson` (`MakeReadOnly(populateMissingResolver: false)`).
     - NativeAOT published binary E2E check (`dotnet publish` or running `./artifacts/aot/dsh` cleanly) verifying `--version`, `--dump-config`, AND a full stdio JSON-RPC `initialize` + `session/create` + `session/prompt` round-trip against an in-process local `TcpListener` mock SSE server!
2. **Update `docs/architecture-decisions.md`:**
   - Record Milestone 6 `(Complete)` with exact test counts across all 9 test assemblies and zero-warning NativeAOT verification.

**Acceptance Criteria:**
- `dotnet test Dsh.slnx --no-restore --blame-hang-timeout 10s -p:TreatWarningsAsErrors=true` passes 100% across all 9 test suites with zero warnings.
- NativeAOT `dsh` publish + E2E test passes cleanly without .NET runtime dependency.
