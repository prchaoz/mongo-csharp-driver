# CSHARP-5419: Replace `InfrastructureUtilities.MongoUri` with a `MongoServerFixture` assembly fixture

## Context

The smoke tests in `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/` read the server address from a static
`InfrastructureUtilities.MongoUri` (env `MONGODB_URI` / `MONGO_URI`, else `mongodb://localhost`). That means a
developer without a local `mongod` cannot run them at all, and there is no single place that decides where the
server comes from.

The previous commit on this branch (`5a74240cf`) added `[assembly: AssemblyFixture(typeof(T))]` support to the
TimeoutEnforcing xunit framework in `MongoDB.TestHelpers`. This change uses it: a `MongoServerFixture`, created once
per test assembly, decides the server source at assembly start (checks) and starts a Testcontainers MongoDB only
when a test first asks for the connection string (deferred initialization via `Lazy<Task<string>>`).

Decisions already made with the user:

| Topic | Decision |
|---|---|
| Server source priority | 1. `MONGODB_URI` / `MONGO_URI` env var; 2. local instance if something listens on `127.0.0.1:27017`; 3. Testcontainers (lowest priority, for compatibility) |
| When the container starts | Deferred: `InitializeAsync` only runs the checks; the `Lazy<Task<string>>` is first awaited when a test reads `ConnectionString` |
| Testcontainers version | `Testcontainers.MongoDb` **4.0.0** (netstandard2.0 asset works on net472/net6.0; its `Microsoft.Extensions.Logging.Abstractions` dependency is 6.0.4, lower than the 8.0.3 of current versions) |
| `net472` in the smoke csproj | Stays unconditional (see "TestHelpers net472" below for the consequence) |

## Design

### `MongoServerFixture` (new, `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoServerFixture.cs`)

Must compile with **C# 7.3** (the smoke csproj sets `LangVersion 7.3` for net472): no `using var`, no target-typed
`new`, no switch expressions, no `await using`.

```csharp
public sealed class MongoServerFixture : IAsyncLifetime
{
    private const string LocalConnectionString = "mongodb://localhost:27017";
    private const int LocalPort = 27017;

    private readonly CancellationTokenSource _cts = new CancellationTokenSource();   // cancels an in-flight container start on dispose
    private Lazy<Task<string>> _connectionString;   // assigned in InitializeAsync
    private MongoDbContainer _container;            // assigned only on the Testcontainers path

    public MongoServerSource Source { get; private set; }   // enum: Environment, Local, Testcontainers (diagnostics)

    // Sync accessor used by the (sync) smoke tests. First access on the Testcontainers path starts the container.
    public string ConnectionString => _connectionString.Value.GetAwaiter().GetResult();
    public Task<string> GetConnectionStringAsync() => _connectionString.Value;

    public Task InitializeAsync()        // checks only, no I/O beyond the port probe
    {
        var envUri = Environment.GetEnvironmentVariable("MONGODB_URI") ?? Environment.GetEnvironmentVariable("MONGO_URI");
        if (!string.IsNullOrEmpty(envUri))      { Source = Environment;    _connectionString = Lazy(Task.FromResult(envUri)); }
        else if (IsLocalPortInUse(LocalPort))   { Source = Local;          _connectionString = Lazy(Task.FromResult(LocalConnectionString)); }
        else                                    { Source = Testcontainers; _connectionString = new Lazy<Task<string>>(StartContainerAsync); }
        return Task.CompletedTask;
    }

    private async Task<string> StartContainerAsync()
    {
        _container = new MongoDbBuilder().Build();   // default image mongo:6.0, random host port, user/pass mongo/mongo
        await _container.StartAsync(_cts.Token);     // Testcontainers 4.0.0: StartAsync(CancellationToken ct = default)
        return _container.GetConnectionString();
    }

    public async Task DisposeAsync()
    {
        _cts.Cancel();                               // abort a start that is still in flight (e.g. image pull)

        if (_connectionString != null && _connectionString.IsValueCreated)
        {
            try { await _connectionString.Value; }   // let the start settle so we never stop a half-started container
            catch (Exception) { /* start failed or was cancelled; still dispose below */ }
        }

        if (_container != null)
        {
            try { await _container.StopAsync(); }    // graceful stop (StopAsync(CancellationToken ct = default)); no token: dispose must not be cancelled
            catch (Exception) { /* best effort */ }

            try { await _container.DisposeAsync(); } // removes the container; talks to the Docker API, so it can throw too
            catch (Exception) { /* best effort */ }
        }

        _cts.Dispose();
    }

    private static bool IsLocalPortInUse(int port)
    {
        // "available to bind" probe, as requested: try to bind 127.0.0.1:port; SocketException => in use.
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); return false; }
        catch (SocketException) { return true; }
        finally { listener.Stop(); }
    }
}
```

Notes:
- `_container` is assigned before `StartAsync` so a failed start is still disposed.
- `Lazy<Task<string>>` uses the default `ExecutionAndPublication` mode, so concurrent first access starts exactly
  one container. A failed start is cached in the lazy, so every test fails with the same Docker error rather than
  re-pulling the image per test.
- If Docker is unavailable on the Testcontainers path, the failure surfaces from the first `ConnectionString` access
  (as a test failure with the Testcontainers exception), not at assembly start. That is the chosen deferred model.
- Cancellation / graceful shutdown: the fixture owns a `CancellationTokenSource`. Its token is passed to
  `StartAsync`, so if the run is torn down while a start is in flight, `DisposeAsync` cancels it instead of waiting
  for the pull to finish. `DisposeAsync` then awaits the lazy task (swallowing the failure/cancellation), calls
  `StopAsync` for a graceful stop, and finally `DisposeAsync` on the container to remove it. Stop and dispose are
  not given the cancelled token, so cleanup always runs.
- `DisposeAsync` on the container is **not** exception-free. Verified against Testcontainers 4.0.0
  `DockerContainer.DisposeAsyncCore`: it returns early only if the container was never created; otherwise it issues
  Docker API calls (stop or delete), which throw if the daemon is unreachable or the container was removed
  externally. Both `StopAsync` and `DisposeAsync` are therefore wrapped individually and swallowed; a failure in
  one still lets the other run, and neither fails the assembly teardown. No reporting, per user request.

### Assembly registration (new, `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/Properties/AssemblyInfo.cs`)

Mirror `tests/MongoDB.Driver.Tests/Properties/AssemblyInfo.cs`:

```csharp
[assembly: TestFramework(XunitExtensionsConstants.TimeoutEnforcingXunitFramework, XunitExtensionsConstants.TimeoutEnforcingFrameworkAssembly)]
[assembly: AssemblyFixture(typeof(MongoServerFixture))]
```

(`CollectionBehavior` is not needed; `xunit.runner.json` already disables parallelization.)

### Test classes

Inject the fixture through the test class constructor (supported by the TimeoutEnforcing class runner via
`GetCombinedFixtureMappings` in `TimeoutEnforcingXunitTestCollectionRunner.AssemblyFixtures.cs`) and replace every
`InfrastructureUtilities.MongoUri` with `_fixture.ConnectionString`:

- `LoggingTests.cs` (line 56), `OpenTelemetryTests.cs` (34, 66), `ArrayMethodTests.cs` (54), `LeftJoinTests.cs` (33):
  add a constructor taking `MongoServerFixture fixture`.
- `LibmongocryptTests.cs` (58, 94): extend the existing `(ITestOutputHelper output)` constructor with the fixture.
- `ValidatePackagesVersionTests.cs`: untouched (no server needed; with deferred start it never triggers a container).

### `InfrastructureUtilities.cs`

Keep the `MongoUri` field for now, but mark it obsolete so no new usage is written against it:

```csharp
[Obsolete("Use the MongoServerFixture assembly fixture (inject it into the test class constructor) and read ConnectionString instead.")]
public static readonly string MongoUri = ...;   // body unchanged
```

After this change nothing in the smoke project references it, so no `#pragma warning disable` is needed.
`AssertLogs` and `GetLoggerFactory` stay unchanged.

### `MongoDB.Driver.SmokeTests.Sdk.csproj`

- Add `<ProjectReference Include="..\..\MongoDB.TestHelpers\MongoDB.TestHelpers.csproj" />` (unconditional; it has no
  driver dependency, so it does not conflict with the `DRIVER_PACKAGE_VERSION` NuGet path used by
  `evergreen/run-smoke-tests.sh`).
- Add `<PackageReference Include="Testcontainers.MongoDb" Version="4.0.0" />` to the common item group.
- Add `<NoWarn>$(NoWarn);xUnit1041</NoWarn>` (the analyzer does not know the assembly-fixture source; harmless on
  analyzers 1.0.0, needed if the analyzer package is ever bumped).
- Add a short XML comment above the net472/net6.0 `Microsoft.Extensions.*` pins noting that Testcontainers raises
  `Microsoft.Extensions.Logging.Abstractions` to 6.0.4 transitively on those TFMs.

### TestHelpers net472 (`tests/MongoDB.TestHelpers/MongoDB.TestHelpers.csproj`)

`tests/BuildProps/Tests.Build.props` adds `net472` only on Windows, but the smoke project keeps `net472`
unconditional and now references TestHelpers, so TestHelpers must build `net472` on every OS. Override after the
import:

```xml
<PropertyGroup>
  <TargetFrameworks>net472;net6.0;net8.0;net10.0</TargetFrameworks>
</PropertyGroup>
```

This is safe: TestHelpers has no OS-specific code (its only `#if` is a debug flag), has no driver dependency, and
already references `Microsoft.NETFramework.ReferenceAssemblies`, which exists for exactly this. The Windows-only
condition dates from CSHARP-4916 (netstandard2.0 removal), not from a build problem. Other test projects are
unaffected. **This is the one change outside the smoke project; flagging it explicitly.**

### Out of scope

- `evergreen/*`: CI already sets `MONGODB_URI`, so it takes the environment path. No change.
- Replica-set / image selection options for the container. Default `mongo:6.0` standalone is enough for the current
  tests (no transactions). Can be added later via `MongoDbBuilder.WithImage/WithReplicaSet`.

## Files

| File | Change |
|---|---|
| `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoServerFixture.cs` | new |
| `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/Properties/AssemblyInfo.cs` | new |
| `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoDB.Driver.SmokeTests.Sdk.csproj` | TestHelpers ref, Testcontainers.MongoDb 4.0.0, NoWarn |
| `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/InfrastructureUtilities.cs` | mark `MongoUri` `[Obsolete]` (kept) |
| `tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/{Logging,OpenTelemetry,ArrayMethod,LeftJoin,Libmongocrypt}Tests.cs` | ctor injection, use `_fixture.ConnectionString` |
| `tests/MongoDB.TestHelpers/MongoDB.TestHelpers.csproj` | net472 on all OSes |
| `docs/plans/01-smoke-tests-mongo-server-fixture.md` | this plan (directory does not exist yet; first entry) |

All new/edited files keep the Apache license header and existing BOM/line-ending conventions.

## Verification

Local state at planning time: Docker daemon not running, nothing on 27017, no `MONGODB_URI`. So locally only the
build and the fail-fast behaviour can be checked unless Docker or a mongod is started.

1. Build, all TFMs on macOS (exercises the TestHelpers net472 override and C# 7.3 compatibility of the fixture):
   ```
   dotnet build tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoDB.Driver.SmokeTests.Sdk.csproj
   ```
2. Build the full solution to confirm nothing else is affected by the TestHelpers change:
   ```
   dotnet build CSharpDriver.sln
   ```
3. Run `ValidatePackagesVersionTests` only: must pass with no Docker and no mongod (proves the deferred start never
   fires for server-free tests):
   ```
   dotnet test tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoDB.Driver.SmokeTests.Sdk.csproj -f net10.0 --filter "FullyQualifiedName~ValidatePackagesVersionTests"
   ```
4. Source-selection paths (run the whole smoke project on net10.0 for each):
   - **Environment**: `MONGODB_URI=mongodb://localhost:27017 dotnet test ...` with a mongod running.
   - **Local**: start a mongod on 27017, no env var; tests connect to it (no container created, check `docker ps`).
   - **Testcontainers**: Docker running, no mongod, no env var; a `mongo:6.0` container appears during the run and is
     removed at the end.
   - **Nothing available**: no Docker, no mongod, no env var; server-dependent tests fail with the Testcontainers
     Docker-endpoint error, `ValidatePackagesVersionTests` still pass, and the run still finishes cleanly
     (DisposeAsync tolerates the failed start).
   - **Cancellation**: the `CancellationTokenSource` only takes effect when `DisposeAsync` runs while a start is still
     in flight (e.g. after a per-test timeout). Killing the test host (Ctrl+C) never reaches `DisposeAsync`; leftover
     containers are then removed by Testcontainers' Ryuk reaper, not by the fixture.
5. `/codex:review` before the commit; commit as `CSHARP-5419: ...` on this branch; `/compact` after.
