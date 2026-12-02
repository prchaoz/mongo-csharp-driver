# Apply the MongoServerFixture server-resolution approach to CoreTestConfiguration / DriverTestConfiguration

## Context

The smoke tests resolve their MongoDB server through `MongoServerFixture` (`tests/SmokeTests/MongoDB.Driver.SmokeTests.Sdk/MongoServerFixture.cs`): env var, then a local server on `127.0.0.1:27017`, then a lazily started Testcontainers container. The main suite instead uses two static classes, `CoreTestConfiguration` and `DriverTestConfiguration`, with a hardcoded `mongodb://localhost` fallback, so integration tests need a pre-provisioned server.

Goal: `MongoDB.Driver.Tests` resolves its server the same way, through an injected assembly fixture, and the container fallback can provide every topology the suite gates on.

Decisions confirmed with the user:

- **Full conversion now**: both static classes are removed, no facade, no static state.
- The assembly fixture does **only resolution and container lifetime** and hands out a **minimal POCO** (one url, source, topology). Client / cluster / version logic lives in a **separate instance class built from the POCO**.
- **One url per POCO**: the test asks for the server it needs (single router or multiple routers).
- Test classes obtain it **asynchronously in `IAsyncLifetime.InitializeAsync`**; the container stays lazy until the first such call.
- Container topologies **mirror Evergreen's layouts with as few containers as possible**.
- The `SINGLE_MONGOS_LB_URI` / `MULTI_MONGOS_LB_URI` handling is **hidden behind a fixture method**.
- Resolution logic is **copied** from the smoke fixture; unifying the two is a later task.

Size: 535 references in 143 files, plus 864 `RequireServer.Check()` calls in 113 files (43 of which reach the config only through `RequireServer`).

## Design

### 1. POCO: `MongoTestServer` (new, `tests/MongoDB.Driver.TestHelpers/`)

```csharp
public sealed class MongoTestServer
{
    public string Url { get; }                    // the one connection string
    public MongoServerSource Source { get; }      // Environment | Local | Container
    public MongoServerTopology Topology { get; }  // Standalone | ReplicaSet | ShardedCluster | LoadBalanced
}
```

`Topology` is always resolved by the fixture before the POCO is handed out:

- `Container`: known from the deployment that was started.
- `Environment` / `Local`: `loadBalanced=true` in the url means `LoadBalanced`; otherwise the fixture runs one `hello` through a short-lived client (`msg: "isdbgrid"` → `ShardedCluster`, `setName` present → `ReplicaSet`, else `Standalone`) and disposes it. This happens inside the lazy async resolution, so it costs nothing until a test asks for a server. A server that cannot be reached fails there with the selection error.

`RequireServer` then gates cluster type on `Server.Topology` instead of asking the cluster description.

### 2. Assembly fixture: `MongoServerFixture` (new, `tests/MongoDB.Driver.TestHelpers/`)

`public sealed class MongoServerFixture : IAsyncLifetime`. Resolution and container lifetime only.

- `InitializeAsync`: decides `Source` (same order and TCP bind probe as the smoke fixture) and creates the `Lazy<Task<...>>` for the deployment. Starts nothing.
- `Task<MongoTestServer> GetServerAsync()`: the default server.
  Environment: `MONGODB_URI` / `MONGO_URI`. Local: `mongodb://localhost`. Container: section 4.
- `Task<MongoTestServer> GetServerWithMultipleShardRoutersAsync()`:
  Environment: `MONGODB_URI_WITH_MULTIPLE_MONGOSES`, default `mongodb://localhost,localhost:27018`. Local: that default. Container: the multi-router url of the deployment; for non-sharded topologies the same server as `GetServerAsync()` (today's "no effect for non-sharded" rule).
- `Task<MongoTestServer> GetLoadBalancedServerAsync(bool multipleMongoses)`: hides the load-balancer variables. Environment: `SINGLE_MONGOS_LB_URI` / `MULTI_MONGOS_LB_URI`. Container: the load-balancer urls when the topology is `load_balanced`. Otherwise throws `SkipException`.
- `Task<DriverTestEnvironment> GetEnvironmentAsync(MongoTestServer server)`: returns the environment for that server, creating it once. See the note in section 3 for why the fixture has to hold these.
- `DatabaseNamespace` / `CollectionNamespace`: plain values that need no server (database name from the env url if present, else the timestamp name), so unit tests that only render namespaces start nothing.
- `DisposeAsync`: dispose the created environments, then cancel / observe / best-effort stop the deployment (copied from the smoke fixture).

### 3. `DriverTestEnvironment` (new, instance class built from the POCO)

`new DriverTestEnvironment(MongoTestServer server)`. Holds everything the two static classes hold today that needs a connection, with the same member names so call sites change mechanically:

`Server`, `Client`, `Cluster`, `CreateMongoClient(...)`, `CreateCluster(...)`, `GetClientSettings()`, `ConnectionString`, `ServerVersion`, `MaxWireVersion`, `StorageEngine`, `NumberOfMongoses`, `ServerApi`, `StartSession()`, `GetServerParameters()`, `GetConnectionDescription()`, the namespace helpers, and `RequireServer()` (replaces `RequireServer.Check()`). Instance `Lazy<T>` fields; `IDisposable`. The constructor also performs the `AddAWSAuthentication()` / `AddAutoEncryption()` registration from the old static ctor.

- `useMultipleShardRouters` / `ClientWithMultipleShardRouters` disappear: a test that needs several routers builds its environment from `GetServerWithMultipleShardRoutersAsync()`.
- Pure functions of their argument (`IsReplicaSet(cluster)`, `GetActualClusterType(cluster)`, `IsSingleNodeReplicaSet(cluster)`, `WaitForAllServersToBeConnected(cluster)`, `GetReplicaSetNumberOfDataBearingMembers(cluster)`, `StartSession(cluster, options)`, `GetCryptSharedLibPath()`) stay static on this type.
- Dropped (no callers): `TearDown`, `DirectClientsToShardRouters`, `CreateDirectClientsTo*`, `TraceSource` getter, `CreateConnectionString`.

Note on caching: xUnit creates a new test class instance per test method, so an environment created in each `InitializeAsync` would open a new cluster and client for every test. The fixture therefore keeps one environment per `MongoTestServer` and disposes them at assembly end. It contains no driver logic itself.

### 4. Container deployments (new, `tests/MongoDB.Driver.TestHelpers/Containers/`)

Selected by `MONGODB_CONTAINER_TOPOLOGY` = `standalone` | `replica_set` (default) | `sharded_cluster` | `load_balanced`; image by `MONGODB_CONTAINER_IMAGE` (default `mongo:latest`, as in the repo's `docker-compose.yml`). Read only when `Source == Container`.

Each layout copies the mongo-orchestration config that Evergreen starts through drivers-evergreen-tools (`evergreen/evergreen.yml:205-231`). **Every process runs in its own container**, so each has its own filesystem and data directory. Initialisation (`rs.initiate`, `addShard`) runs through `ExecAsync` + `mongosh`.

| Topology | Evergreen config mirrored | Containers | Url | Multi-router url |
|---|---|---|---|---|
| `standalone` | `servers/basic.json` | 1: mongod | `mongodb://localhost:P` | same |
| `replica_set` | `replica_sets/basic.json` | 3: `repl0` with 2 data-bearing members + 1 arbiter | `mongodb://localhost:P1,localhost:P2/?replicaSet=repl0` | same |
| `sharded_cluster` | `sharded_clusters/basic.json` | 6: config server, shard `sh01` (3 members), 2 mongos | `mongodb://localhost:M1` | `mongodb://localhost:M1,localhost:M2` |
| `load_balanced` | `sharded_clusters/basic-load-balancer.json` + `run-load-balancer.sh` | 7: as sharded with `loadBalancerPort` on both mongos, plus `haproxy` (two frontends, `send-proxy-v2`) | `mongodb://localhost:L1/?loadBalanced=true` | `mongodb://localhost:L2/?loadBalanced=true` |

The sharded urls match what `evergreen/run-tests.sh` exports (single router as `MONGODB_URI`, both as `MONGODB_URI_WITH_MULTIPLE_MONGOSES`); the load-balanced urls match `run-load-balancer-tests.sh`.

**Addressing.** Members must advertise addresses that work both between containers and from the test process: SDAM follows advertised hosts, and `GetStorageEngine` connects to the host listed in `config.shards`. Docker network aliases are not resolvable from the host, so the containers of one deployment **share a single network namespace** (Docker `NetworkMode = container:<first>`, set through `WithCreateParameterModifier`; the same model as a Kubernetes pod). Each process listens on its own free port; the first container publishes all of them 1:1. Every member then advertises `localhost:<port>`, which is valid inside the shared namespace and from the host, exactly like Evergreen where everything is on `localhost`. Storage stays isolated per container; only the network is shared.

This is the one part not provable from reading code, so commit 1 starts with a spike of the 3-container replica set. Fallback if Testcontainers 4.0.0 or the Docker runtime rejects the shared namespace: a user-defined network with members advertising `host.docker.internal:<port>` (plus `WithExtraHost(..., "host-gateway")` on Linux), which additionally needs that name to resolve on the host.

Differences from Evergreen, all deliberate:

- **Ports**: the containers publish free host ports chosen at start, not the fixed numbers the Evergreen configs use (27017 / 27018 / 27217-27219 / 27050-27051 / 8000-8001). This has nothing to do with Evergreen's own machines, which are unaffected: Evergreen keeps provisioning through mongo-orchestration and passes `MONGODB_URI`, so the container path never runs there. The reason is local to whichever machine runs the containers (a developer machine or a GitHub runner): if the containers always published 27017 etc., two test processes on that machine could not both start a deployment. That happens when `dotnet test` is run without `-f` (one test process per target framework, started concurrently) or when two checkouts are tested at once; the second `docker run` fails with "port is already allocated". Free ports avoid that, and nothing in the tests depends on the port numbers because they only see the url in the POCO.
- **No auth / TLS / compressor variants**: those axes remain Evergreen-only. `enableTestCommands=1` is set on every process, as mongo-orchestration does by default.

Built on the core `Testcontainers` 4.0.0 `ContainerBuilder`, not `MongoDbBuilder` (it forces auth with a key file and initiates the set with the unreachable in-container address `127.0.0.1:27017`). Containers that join the shared namespace have no port mappings of their own, so their readiness uses log-message / command wait strategies.

### 5. How code obtains the environment

- **Test classes**: `ctor(MongoServerFixture fixture)` stores the fixture; the class implements `IAsyncLifetime`:
  `_environment = await _fixture.GetEnvironmentAsync(await _fixture.GetServerAsync());`
  then `CoreTestConfiguration.X` / `DriverTestConfiguration.X` → `_environment.X`, `RequireServer.Check()` → `_environment.RequireServer()`, url reads → `_environment.Server.Url`.
- **Classes that mix unit and integration tests**: `InitializeAsync` runs for every test, so awaiting there would start a container for the unit tests as well (and fail them where Docker is absent). In those classes only the tests that need a server await the environment (those methods become `async Task`).
- **Base classes** do it once for their subclasses: `OperationTestBase` (37 derived), `Linq3IntegrationTest` (43), Linq2 `IntegrationTestBase` (4), `MongoClientJsonDrivenTestRunnerBase`. `LoggableTestClass` is unchanged.
- **`MongoDatabaseFixture`** (243 derived class fixtures, none with a ctor) becomes `IAsyncLifetime` and fetches the environment in its own `InitializeAsync`; `IntegrationTest<TFixture>` subclasses (241) read `Fixture.Environment` and need no change of their own. To avoid 243 ctor-forwarding edits, the TimeoutEnforcing class runner gets one small hook: a class fixture implementing `IAssemblyFixtureAware<T>` (new, `tests/MongoDB.TestHelpers`) is handed the assembly fixture right after construction. If xUnit's ordering does not allow that before `InitializeAsync`, fall back to forwarding constructors.
- **Static helpers** (`FailPoint`, `EncryptionTestHelper`, `MultipleRegistriesTestHelpers`, private static helpers in 4 test classes) take the environment as a parameter.
- **Static constructors that seed data** (16 classes: `AggregateFluent*Tests`, two `FieldDefinitionBuilderUInt*Tests`, 9 `Linq3ImplementationWithLinq2Tests`) move into `InitializeAsync` with a once-only guard; 4 `static readonly` fields initialised from `MaxWireVersion` become instance fields.
- **Spec runners** pass the environment down the chains they already build from a test instance (`UnifiedTestSpecRunner` → `UnifiedTestRunner` → `UnifiedEntityMap` / `UnifiedTestOperationFactory` → operations; `JsonDrivenTestFactory` → `JsonDrivenAssert*Test` / `JsonDrivenRunAdminCommandTest`). Targeted fail points use the multi-router environment. The unused `JsonDrivenTestRunner` (`IJsonDrivenTestRunner.cs`) is deleted.
- **Load-balancer tests** (`LoadBalancingIntegrationTests.cs:738-760`, `UnifiedTestSpecRunner.cs:181-209`): both `#if DEBUG` / `#else` gates are replaced by `await _fixture.GetLoadBalancedServerAsync(...)`. The DEBUG branch that overwrites `MONGODB_URI` at runtime for a local nginx is removed (it depends on static re-reads); `RequireServer.LoadBalancing` loses `ignorePreviousSetup`.

### 6. Project and registration

- `MongoDB.Driver.TestHelpers.csproj`: add `Testcontainers` 4.0.0 (strong-name signed; keeps `Microsoft.Extensions.Logging.Abstractions` at 6.0.4 on net472/net6.0, as in the smoke csproj).
- `tests/MongoDB.Driver.Tests/Properties/AssemblyInfo.cs`: `[assembly: AssemblyFixture(typeof(MongoServerFixture))]`; `NoWarn xUnit1041` in the csproj, as in the smoke project.
- Delete `CoreTestConfiguration.cs` and `DriverTestConfiguration.cs`.
- Docs: `tests/MongoDB.Driver.TestHelpers/AGENTS.md`, `CONTRIBUTING.md` env-var tables, and this plan copied to `docs/plans/03-driver-test-server-fixture.md`.

## Commit sequence

Each commit builds; `/codex:review` before each; message `CSHARP-5419: ...`. The statics stay until step 5 so intermediate commits compile.

1. Container deployments + `Testcontainers` package (spike of the shared-namespace replica set first).
2. `MongoTestServer`, `MongoServerFixture`, `DriverTestEnvironment`, assembly registration.
3. `IAssemblyFixtureAware<T>` hook, `MongoDatabaseFixture`, `IntegrationTest`, environment-taking `RequireServer` / `FailPoint` entry points (old ones kept for now).
4. Migrate test classes by area, one commit each: `Core/Operations`, rest of `Core`, `Linq`, `Specifications` + `UnifiedTestOperations` + `JsonDrivenTests`, `Encryption`, `MultipleRegistries`, remaining root-level tests.
5. Delete the two static classes and the old `RequireServer` / `FailPoint` entry points; load-balancer gate change.
6. Docs.

## Risks

- Between steps 2 and 5, migrated and unmigrated tests hold separate clusters (and, with no local server, would resolve different servers). Transient.
- Integration test classes now start the container in `InitializeAsync` even when every test in them ends up skipped (accepted).
- The shared-network-namespace addressing is unproven with Testcontainers 4.0.0 until the spike in commit 1; the fallback is described in section 4.
- Six or seven containers for the sharded and load-balanced topologies need noticeably more memory and start-up time than a single node.
- Resolving `Topology` for `Environment` / `Local` adds one extra `hello` round trip per test run.
- `mongo:latest` is unpinned; a pinned default is an easy alternative.
- Free-port selection has a small race between probing and container start.
- Local Windows debugging of load-balancer tests through nginx (the removed DEBUG branch) is replaced by the `load_balanced` container topology.
- With no server and no Docker, integration tests fail with a Docker error instead of a 30 s selection timeout.
- net472 builds only on Windows for these projects, so that TFM is verified on Evergreen.

## Verification

1. Baseline before any change: full `dotnet test tests/MongoDB.Driver.Tests/MongoDB.Driver.Tests.csproj -f net10.0` against the local server; record passed / failed / skipped.
2. After each commit: `dotnet build CSharpDriver.sln`, plus the test classes of the migrated area.
3. After step 5: full run against the local server; results must match the baseline (skips compared by name). Repeat with `MONGODB_URI=mongodb://localhost:27017`.
4. Container paths need port 27017 free, so the local mongod must be stopped first; I will ask before doing that. Then per `MONGODB_CONTAINER_TOPOLOGY` value run a representative gated set and confirm the tests run rather than skip: transactions and a `ReplicaSetDataBearingMembers(2)` test for `replica_set`; `PinnedShardRouterTests` and `RetryWriteOnOtherMongos` for `sharded_cluster`; `--filter "Category=SupportLoadBalancing"` for `load_balanced`. Confirm `docker ps` is empty afterwards.
5. Unit-only run (`--filter "Category!=Integration"`) with 27017 free: no container is started.
