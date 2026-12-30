# Milestone 6 Design: Reflection-Free NativeAOT Compilation (`Ideation/10.md`)

**Date:** 2026-12-07  
**Branch:** `feat/native-aot` (from `main` @ `9392db6`)  
**Source Spec:** [`Ideation/10.md`](../../Ideation/10.md)

## Goal

Eliminate all runtime reflection serialization, reflection-based schema generation, dynamic assembly loading, and POCO property reflection across the solution so `Directory.Build.props` can enable `<IsAotCompatible>true</IsAotCompatible>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `Dsh.Cli` compiles cleanly to a single-file NativeAOT binary (`PublishAot=true`, `JsonSerializerIsReflectionEnabledByDefault=false`), and a new `tests/Dsh.AotVerification.Tests` project enforces zero-reflection behavior in regular `dotnet test` runs.

## Verified Adjustments Against Existing Codebase

Auditing `Ideation/10.md` against the Milestone 1–5 codebase identifies these exact requirements and discrepancies:

1. **Preserve `LosslessJson` invariants while freezing resolver chain (`MakeReadOnly(populateMissingResolver: false)`):**
   - Retain the `JsonElement` `ValueKind == JsonValueKind.Undefined` rejection guard in `LosslessJson.Snapshot` (tested by `CoreSessionTests`).
   - Retain `ResolveSerializationType` in `LosslessJson.Snapshot(object, string)` so runtime instances of polymorphic derived types (`AppendSurfaceOp`, `TextBlock`, `StopFinish`, `RawStreamRecord`, etc.) serialize under their `[JsonPolymorphic]` base type (`SurfaceOp`, `ContentBlock`, `FinishReason`, `AssistantStreamRecord`) with type discriminators intact.
   - Add AOT-safe generic `JsonTypeInfo<T>`-backed helpers (`Snapshot<T>`, `Deserialize<T>(JsonElement)`, `Deserialize<T>(ReadOnlySpan<byte>)`, `SerializeToUtf8Bytes<T>`, `Serialize<T>(Stream, T)`, `SerializeToElement<T>`, `GetRequiredTypeInfo<T>()`) and use them everywhere instead of passing `LosslessJson.Options` to reflection `JsonSerializer` methods (which triggers `IL2026` / `IL3050` warnings under `EnableAotAnalyzer`).

2. **Full coverage of actual solution DTOs across all assemblies:**
   - Replace `Ideation/10.md`'s assumed names with the codebase's real DTO names:
     - `Dsh.Session.WorkingDirectory`: `WorkingDirectoryChangedData`, `GetWorkingDirectoryArgs`, `GetWorkingDirectoryOutput`, `ChangeWorkingDirectoryArgs`, `ChangeWorkingDirectoryOutput`.
     - `Dsh.Tool.ShellPersistent`: `ShellCommandArgs`, `ShellExecutionResult`.
     - `Dsh.Tool.ReadImage`: `ReadImageArgs`, `ReadImageOutput`.
     - `Dsh.Core.Agent`: add `AgentJsonContext` (`ModelSelection`) so `ReactLoopAgent` session resume of `model/selection` events stays AOT-safe.
     - `Dsh.Core.AgentLoop`: include `InboxSpliceData` alongside `AssistantAttemptData` and `AssistantMessageWithStreamData`.
     - `Dsh.Session.Projection`: add `ProjectionJsonContext` (`TurnBoundaryState`, `ProjectionSnapshot`, `ProjectionCheckpointRow`, `ProjectionCheckpoint`) and update `ProjectionTypes.cs` to call `LosslessJson.Deserialize<TState>(element)`.
     - `Dsh.Compaction.Basic`: include `ShadowedRange`, `CompactionStartData`, `CompactionSummaryData`, `CompactionEndData`, `CompactionPruneData`, `ContextPressureState`, `ContextPressureView`, `IReadOnlyList<int>`.
     - `Dsh.Cli`: add `CliJsonContext` (`WriteIndented = true`, `ProfileManifest`) in `ProfileStore.cs` instead of `new JsonSerializerOptions { WriteIndented = true }`.
     - `Dsh.Llm.Core` & `Dsh.Core.Session`: include all concrete `FinishReason` / `StreamChunk` subtypes plus basic primitive/object types (`JsonObject`, `string`, `int`, `bool`, `double`, `object`, `IReadOnlyList<string>`, `IReadOnlyDictionary<string, string>`).
   - Ensure `JsonRpcRequestFrame`, `JsonRpcNotificationFrame`, `JsonRpcResponseFrame`, and `JsonlHeaderLine` match accessibility of their owning `public` `JsonSerializerContext` (`SdkProtocolJsonContext`, `JsonlPersistenceJsonContext`) so C# source generation does not hit `CS0053`.

3. **Preserve `JsonRpcLineTransport` write gating & `JsonlFrameCodec` error taxonomy:**
   - Update `JsonRpcLineTransport.WriteFrameAsync<T>` using `JsonSerializer.SerializeToUtf8Bytes(frame, typeInfo)` while preserving `ExecuteWithWriteGateAsync`, `FlushWriterCoreAsync`, and `DispatchIncomingRequestAsync`'s `_responseSentHandler` hook.
   - Replace all `new { }` frames in `JsonRpcLineTransport`, `HarnessSdkJsonRpcServer`, and `HarnessClient` with `EmptyJsonObject.Instance`.
   - In `JsonlFrameCodec.ParseAndValidateHeaderLine` and `DeserializeContiguousEvent`, deserialize directly with `JsonlPersistenceJsonContext.Default.*` (or map null/`InvalidOperationException` cleanly to `SessionPersistenceCorruptionException` / `JsonException`) so corrupt `"null"` lines still throw `SessionPersistenceCorruptionException`.

4. **Preserve `!ctx sdkAppStartup.exitedEarly` without `Type.GetProperty` reflection:**
   - Removing `Type.GetProperty` fallback from `ExpressionEvaluator.ReadContextPath` breaks `dsh-sdk-minimal`'s `!ctx sdkAppStartup.exitedEarly` unless `SdkAppStartupInfo` implements `IExpressionServiceReader`.
   - Add `Cordis.Net.Loader` reference to `Dsh.Sdk.App` (acyclic) and implement `IExpressionServiceReader` on `SdkAppStartupInfo` (`exitedEarly`, `model`, `maxTokens`, `reasoningEffort`).

5. **Global analyzer & test-suite hygiene:**
   - Root `Directory.Build.props` applies `<IsAotCompatible>`, `<EnableTrimAnalyzer>`, and `<EnableAotAnalyzer>` globally across both `src/` and `tests/`. Existing test assemblies must also register small `[ModuleInitializer]` `JsonSerializerContext`s for test-only DTOs (`GreetArgs`, `AddArgs`, `OffloadImageData`, etc.) and avoid `new { }` / reflection `JsonSerializer` calls (`JsonObject` / `EmptyJsonObject.Instance` / `JsonDocument`).
   - Add `<JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>` and `<PublishAot>true</PublishAot>` in `Dsh.Cli.csproj` (`ILCompiler 10.0.12` + `runtime.linux-x64.Microsoft.DotNet.ILCompiler 10.0.12` verified present in offline NuGet cache) plus `Dsh.AotVerification.Tests`, and verify a real `dotnet publish -c Release -r linux-x64` binary.
